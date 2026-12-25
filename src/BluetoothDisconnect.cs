using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// Win32 Bluetooth ACL disconnect (IOCTL_BTH_DISCONNECT_DEVICE = 0x41000C) and multi-source DualSense MAC resolver.
// Uses only standard user-mode Win32 APIs (BluetoothAPIs.dll, kernel32.dll, cfgmgr32.dll, hid.dll) so it works
// identically on unpacked builds and Microsoft Store MSIX packages with zero kernel driver changes.
internal static class BluetoothDisconnect
{
    internal const uint IoctlBthDisconnectDevice = 0x41000Cu;
    const uint FileShareReadWrite = 3u;
    const uint OpenExisting = 3u;
    const uint GenericRead = 0x80000000u;
    const int ErrorInvalidParameter = 87;
    const int ErrorDeviceNotConnected = 1167;
    const uint CmGetIdListFilterEnumerator = 0x00000001;
    const int CrBufferSmall = 0x1A;

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern nint BluetoothFindFirstRadio(ref BluetoothProbe.BluetoothFindRadioParams pbtfrp, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextRadio(nint hFind, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindRadioClose(nint hFind);

    [DllImport("BluetoothAPIs.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint BluetoothFindFirstDevice(
        ref BluetoothProbe.BluetoothDeviceSearchParams pbtsp,
        ref BluetoothProbe.BluetoothDeviceInfo pbtdi);

    [DllImport("BluetoothAPIs.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextDevice(nint hFind, ref BluetoothProbe.BluetoothDeviceInfo pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindDeviceClose(nint hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(
        nint hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint attr, uint mode, uint flags, nint template);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] buffer, int length);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint node, string id, int flags);

    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out uint parent, uint node, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_IDW(uint node, StringBuilder id, int length, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    internal static bool IsValidMac(ulong btAddress) =>
        btAddress != 0 && (btAddress >> 48) == 0 && btAddress != 0xFFFFFFFFFFFFUL;

    internal static string FormatMacMasked(ulong btAddress)
    {
        if (!IsValidMac(btAddress)) return "invalid";
        ulong a = btAddress & 0xFFFFFFFFFFFFUL;
        return $"**:**:**:{(a >> 16) & 0xFF:X2}:{(a >> 8) & 0xFF:X2}:{a & 0xFF:X2}";
    }

    static bool IsHexChar(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    static bool TryParseHex12(ReadOnlySpan<char> hex, out ulong btAddress)
    {
        btAddress = 0;
        if (hex.Length != 12) return false;
        ulong value = 0;
        for (int i = 0; i < 12; i++)
        {
            char c = hex[i];
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1
            };
            if (digit < 0) return false;
            value = (value << 4) | (uint)digit;
        }
        if (!IsValidMac(value)) return false;
        btAddress = value;
        return true;
    }

    static string StripBracedGuids(string input)
    {
        if (!input.Contains('{')) return input;
        var sb = new StringBuilder(input.Length);
        int depth = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '{') { depth++; continue; }
            if (c == '}') { if (depth > 0) depth--; continue; }
            if (depth == 0) sb.Append(c);
        }
        return sb.ToString();
    }

    // Extracts a 48-bit Bluetooth MAC from Windows PnP instance IDs and HID interface paths:
    //   1) BTHENUM\DEV_AABBCCDDEEFF\... or \\?\BTHENUM#DEV_AABBCCDDEEFF#...
    //   2) BTHENUM\{00001124-...}_VID&0002054C_PID&0CE6\8&...&0_AABBCCDDEEFF_C00000000
    //   3) HID\{00001124-...}_VID&0002054C_PID&0CE6\8&...&0_AABBCCDDEEFF_C00000000
    // Strips braced {GUID} tokens first so the Bluetooth Base UUID tail (00805F9B34FB) is never misread as a MAC.
    internal static bool TryParseMacFromInstanceId(string? instanceIdOrPath, out ulong btAddress)
    {
        btAddress = 0;
        if (string.IsNullOrWhiteSpace(instanceIdOrPath)) return false;

        string clean = StripBracedGuids(instanceIdOrPath.Trim());
        string upper = clean.ToUpperInvariant();

        // Priority 1: explicit DEV_<12-hex> segment with strict delimiters.
        int searchFrom = 0;
        while (searchFrom < upper.Length)
        {
            int idx = upper.IndexOf("DEV_", searchFrom, StringComparison.Ordinal);
            if (idx < 0) break;
            bool leftOk = idx == 0 || upper[idx - 1] is '\\' or '#' or '&' or '_';
            int hexStart = idx + 4;
            int hexEnd = hexStart + 12;
            bool rightOk = hexEnd <= upper.Length &&
                           (hexEnd == upper.Length || upper[hexEnd] is '\\' or '#' or '&' or '_');
            if (leftOk && rightOk && TryParseHex12(upper.AsSpan(hexStart, 12), out btAddress))
                return true;
            searchFrom = idx + 4;
        }

        // Priority 2: Bluetooth service instance suffix (e.g. ...&0_AABBCCDDEEFF_C00000000 or ...&AABBCCDDEEFF_C00000000)
        // Only inspect when the ID clearly belongs to a Bluetooth enumerator / Bluetooth DualSense HID path.
        bool isBtId = upper.Contains("BTHENUM", StringComparison.Ordinal)
                   || upper.Contains("BTHLE", StringComparison.Ordinal)
                   || instanceIdOrPath.Contains("00001124-0000-1000-8000-00805F9B34FB", StringComparison.OrdinalIgnoreCase)
                   || upper.Contains("VID&0002054C", StringComparison.Ordinal)
                   || upper.Contains("VID&02054C", StringComparison.Ordinal);
        if (!isBtId) return false;

        // Extract the instance segment (3rd backslash/hash-separated component after enumerator + hardware ID).
        string norm = upper;
        if (norm.StartsWith(@"\\?\", StringComparison.Ordinal) || norm.StartsWith(@"\??\", StringComparison.Ordinal))
            norm = norm[4..];
        string[] parts = norm.Split(['\\', '#'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;

        // In paths like HID\{...}_VID&0002054C_PID&0CE6\8&1234&0&0000 or BTHENUM\...\8&1234&0_AABBCCDDEEFF_C00000000,
        // inspect the 3rd segment (instance ID) for a 12-hex token preceded by '&' or '_' and followed by '_C<hex>' or end.
        string inst = parts[2];
        for (int i = 0; i <= inst.Length - 12; i++)
        {
            if (i > 0 && inst[i - 1] is not ('_' or '&')) continue;
            int end = i + 12;
            if (end < inst.Length && IsHexChar(inst[end])) continue;
            bool suffixOk = end == inst.Length
                || inst[end] is '&' or '_';
            if (!suffixOk) continue;
            if (TryParseHex12(inst.AsSpan(i, 12), out ulong candidate))
            {
                // Reject the standard Bluetooth Base UUID suffix even if somehow present outside braces.
                if (candidate == 0x00805F9B34FBUL) continue;
                btAddress = candidate;
                return true;
            }
        }
        return false;
    }

    // Parses DualSense / DualSense Edge Feature Report 0x09 (20 bytes):
    //   buf[0]    = 0x09 (Report ID)
    //   buf[1..6] = Controller Bluetooth MAC address in little-endian byte order (LSB first)
    //   buf[16..19] = CRC32(seed=0xA3, buf[0..15]) over Bluetooth
    internal static bool TryParseMacFromFeature09(ReadOnlySpan<byte> buf, out ulong btAddress, bool isBluetooth = false)
    {
        btAddress = 0;
        if (buf.Length < 7 || buf[0] != 0x09) return false;
        if (isBluetooth)
        {
            if (buf.Length < 20) return false;
            uint expected = Reports.Crc(0xa3, buf[..16]);
            uint actual = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(16, 4));
            if (actual != expected) return false;
        }
        ulong addr = ((ulong)buf[1])
                   | ((ulong)buf[2] << 8)
                   | ((ulong)buf[3] << 16)
                   | ((ulong)buf[4] << 24)
                   | ((ulong)buf[5] << 32)
                   | ((ulong)buf[6] << 40);
        if (!IsValidMac(addr)) return false;
        btAddress = addr;
        return true;
    }

    // Source 1 (preferred, zero HID I/O): parse directly from HID path or walk CM_Get_Parent up to BTHENUM\DEV_<MAC>.
    internal static bool TryGetMacFromDevNodeParents(string? hidDevicePath, out ulong btAddress)
    {
        btAddress = 0;
        if (string.IsNullOrWhiteSpace(hidDevicePath)) return false;
        if (TryParseMacFromInstanceId(hidDevicePath, out btAddress))
            return true;

        try
        {
            string instanceId = hidDevicePath.Trim();
            if (instanceId.Contains('#'))
            {
                string[] parts = instanceId.Split('#');
                if (parts.Length >= 4)
                    instanceId = @"HID\" + parts[1] + @"\" + parts[2];
            }
            if (CM_Locate_DevNodeW(out uint node, instanceId, 0) != 0)
                return false;

            var sb = new StringBuilder(512);
            for (int depth = 0; depth < 10 && CM_Get_Parent(out uint parent, node, 0) == 0; depth++)
            {
                node = parent;
                sb.Clear();
                if (CM_Get_Device_IDW(node, sb, sb.Capacity, 0) != 0)
                    break;
                if (TryParseMacFromInstanceId(sb.ToString(), out btAddress))
                    return true;
            }
        }
        catch { }
        return false;
    }

    // Source 2 (fallback A): query DualSense Feature Report 0x09 over a shared read-only handle with bounded timeout.
    internal static bool TryReadMacFromHidFeature09(string? hidDevicePath, out ulong btAddress)
    {
        btAddress = 0;
        string norm = Reports.NormalizeDevicePath(hidDevicePath);
        if (norm.Length == 0) return false;
        try
        {
            ulong resolved = 0;
            bool ok = false;
            Reports.TryRunBounded(() =>
            {
                SafeFileHandle h = CreateFileW(norm, 0, FileShareReadWrite, 0, OpenExisting, 0, 0);
                if (h.IsInvalid)
                {
                    h.Dispose();
                    h = CreateFileW(norm, GenericRead, FileShareReadWrite, 0, OpenExisting, 0, 0);
                }
                if (h.IsInvalid)
                {
                    h.Dispose();
                    return;
                }
                using (h)
                {
                    var buf = new byte[20];
                    buf[0] = 0x09;
                    if (HidD_GetFeature(h, buf, buf.Length) && TryParseMacFromFeature09(buf, out ulong addr, isBluetooth: true))
                    {
                        resolved = addr;
                        ok = true;
                    }
                }
            }, 400);
            if (ok)
            {
                btAddress = resolved;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    // Source 3 (fallback B): enumerate currently connected Bluetooth DualSense/Edge devices;
    // succeeds ONLY when exactly one connected DualSense/Edge exists so multi-controller setups never disconnect the wrong pad.
    internal static bool TryFindUniqueConnectedDualSenseAddress(out ulong btAddress)
    {
        btAddress = 0;
        try
        {
            string[] bthIds = EnumerateBthEnumIds();
            var search = new BluetoothProbe.BluetoothDeviceSearchParams
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothProbe.BluetoothDeviceSearchParams>(),
                fReturnAuthenticated = true,
                fReturnRemembered = true,
                fReturnUnknown = false,
                fReturnConnected = true,
                fIssueInquiry = false,
                cTimeoutMultiplier = 0,
                hRadio = 0
            };
            var info = new BluetoothProbe.BluetoothDeviceInfo
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothProbe.BluetoothDeviceInfo>()
            };
            nint hFind = BluetoothFindFirstDevice(ref search, ref info);
            if (hFind == 0) return false;

            ulong foundAddr = 0;
            int matchCount = 0;
            try
            {
                do
                {
                    if (!info.fConnected) continue;
                    ulong addr = info.Address & 0xFFFFFFFFFFFFUL;
                    if (!IsValidMac(addr)) continue;

                    string macHex = BluetoothProbe.FormatMacHex(addr);
                    bool matched = false;
                    bool sawExplicitHw = false;
                    for (int i = 0; i < bthIds.Length; i++)
                    {
                        string id = bthIds[i];
                        if (!id.Contains(macHex, StringComparison.OrdinalIgnoreCase)) continue;
                        if (id.Contains("VID", StringComparison.OrdinalIgnoreCase) && id.Contains("PID", StringComparison.OrdinalIgnoreCase))
                            sawExplicitHw = true;
                        if (BluetoothProbe.MatchDualSense(null, id, out _))
                        {
                            matched = true;
                            break;
                        }
                    }
                    if (!matched && !sawExplicitHw)
                        matched = BluetoothProbe.MatchDualSense(info.szName, null, out _);

                    if (matched)
                    {
                        matchCount++;
                        foundAddr = addr;
                        if (matchCount > 1) return false;
                    }
                    info.dwSize = (uint)Marshal.SizeOf<BluetoothProbe.BluetoothDeviceInfo>();
                }
                while (BluetoothFindNextDevice(hFind, ref info));
            }
            finally
            {
                BluetoothFindDeviceClose(hFind);
            }
            if (matchCount == 1 && IsValidMac(foundAddr))
            {
                btAddress = foundAddr;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool TryResolveBluetoothAddress(
        string? hidDevicePath,
        Func<byte[], bool>? readFeature09,
        out ulong btAddress,
        out string source)
    {
        if (TryGetMacFromDevNodeParents(hidDevicePath, out btAddress))
        {
            source = "devnode";
            return true;
        }

        if (readFeature09 != null)
        {
            try
            {
                var buf = new byte[20];
                buf[0] = 0x09;
                if (readFeature09(buf) && TryParseMacFromFeature09(buf, out btAddress, isBluetooth: true))
                {
                    source = "feature09-stream";
                    return true;
                }
            }
            catch { }
        }
        else if (TryReadMacFromHidFeature09(hidDevicePath, out btAddress))
        {
            source = "feature09";
            return true;
        }

        if (TryFindUniqueConnectedDualSenseAddress(out btAddress))
        {
            source = "btapi";
            return true;
        }

        btAddress = 0;
        source = "";
        return false;
    }

    // Sends IOCTL_BTH_DISCONNECT_DEVICE (0x41000C) with the 8-byte little-endian BTH_ADDR to local Bluetooth radios.
    // Targets ONLY this specific MAC address (never touches Bluetooth mice, headsets, or other devices).
    internal static bool DisconnectByAddress(ulong btAddress, out int win32Error)
    {
        win32Error = 0;
        if (!IsValidMac(btAddress))
        {
            win32Error = ErrorInvalidParameter;
            return false;
        }

        try
        {
            var findParams = new BluetoothProbe.BluetoothFindRadioParams
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothProbe.BluetoothFindRadioParams>()
            };
            nint hFind = BluetoothFindFirstRadio(ref findParams, out nint hRadio);
            if (hFind == 0)
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error == 0) win32Error = ErrorDeviceNotConnected;
                return false;
            }

            int lastErr = ErrorDeviceNotConnected;
            try
            {
                do
                {
                    if (hRadio == 0) continue;
                    try
                    {
                        ulong addr = btAddress & 0xFFFFFFFFFFFFUL;
                        if (DeviceIoControl(hRadio, IoctlBthDisconnectDevice, ref addr, sizeof(ulong), 0, 0, out _, 0))
                        {
                            win32Error = 0;
                            return true;
                        }
                        int err = Marshal.GetLastWin32Error();
                        if (err != 0) lastErr = err;
                    }
                    finally
                    {
                        CloseHandle(hRadio);
                    }
                }
                while (BluetoothFindNextRadio(hFind, out hRadio));
            }
            finally
            {
                BluetoothFindRadioClose(hFind);
            }
            win32Error = lastErr;
            return false;
        }
        catch
        {
            win32Error = ErrorDeviceNotConnected;
            return false;
        }
    }

    static string[] EnumerateBthEnumIds()
    {
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (CM_Get_Device_ID_List_SizeW(out uint len, "BTHENUM", CmGetIdListFilterEnumerator) != 0 || len <= 1)
                    return [];
                var buf = new char[len];
                int cr = CM_Get_Device_ID_ListW("BTHENUM", buf, len, CmGetIdListFilterEnumerator);
                if (cr == CrBufferSmall) continue;
                if (cr != 0) return [];
                var list = new List<string>(16);
                int start = 0;
                for (int i = 0; i < buf.Length; i++)
                {
                    if (buf[i] != '\0') continue;
                    if (i == start) break;
                    list.Add(new string(buf, start, i - start));
                    start = i + 1;
                }
                return [.. list];
            }
            return [];
        }
        catch { return []; }
    }
}

// Pure-C# drift-resistant Bluetooth idle inactivity state machine.
// Guarantees:
//  - Never times or triggers on USB wired connections, when disabled (0), or when input frames cannot be observed.
//  - Ignores minor stick drift (<=24/128 ~= 18.75%), trigger deadzone noise (<=20/255), and stationary gyro/accel noise.
//  - Resets cleanly on observation gaps (>2s, e.g. UIPI-blocked Direct mode or sleep/resume) to prevent false disconnects.
//  - Debounces triggered disconnects (15s cooldown; 60s backoff on Win32 IOCTL failure).
internal sealed class BtIdleTracker
{
    internal static readonly int[] AllowedMinutes = [0, 5, 10, 15, 30];
    internal const int StickDeltaThreshold = 24;
    internal const int TriggerThreshold = 20;
    internal const long ObservationStaleMs = 2_000;
    internal const long CooldownAfterTriggerMs = 15_000;
    internal const long FailureBackoffMs = 60_000;

    // Mask out L2 (bit 14) and R2 (bit 15) bits derived from analog LT/RT > 0 in Frame.Parse
    // so tiny trigger resting noise (e.g. LT = 3) never bypasses TriggerThreshold.
    const int TriggerDerivedBitMask = (1 << 14) | (1 << 15);

    internal static bool IsValidMinutes(int minutes) => Array.IndexOf(AllowedMinutes, minutes) >= 0;
    internal static int NormalizeMinutes(int minutes) => IsValidMinutes(minutes) ? minutes : 0;
    internal static int IndexOfMinutes(int minutes)
    {
        int idx = Array.IndexOf(AllowedMinutes, minutes);
        return idx >= 0 ? idx : 0;
    }
    internal static int MinutesAtIndex(int index) =>
        index >= 0 && index < AllowedMinutes.Length ? AllowedMinutes[index] : 0;

    internal static string[] Labels =>
    [
        L.T("关闭", "Off"),
        L.T("5 分钟", "5 min"),
        L.T("10 分钟", "10 min"),
        L.T("15 分钟", "15 min"),
        L.T("30 分钟", "30 min")
    ];

    internal static bool HasUserActivity(Frame f)
    {
        if ((f.Bits & ~TriggerDerivedBitMask) != 0) return true;
        if (f.LT > TriggerThreshold || f.RT > TriggerThreshold) return true;
        if (Math.Abs(f.LX - 128) > StickDeltaThreshold ||
            Math.Abs(f.LY - 128) > StickDeltaThreshold ||
            Math.Abs(f.RX - 128) > StickDeltaThreshold ||
            Math.Abs(f.RY - 128) > StickDeltaThreshold)
            return true;
        if (f.Contacts > 0) return true;
        return false;
    }

    bool tracking;
    string trackedPath = "";
    int lastTimeoutMinutes;
    long idleSinceMs = -1;
    long lastObservedFrameMs = -1;
    long cooldownUntilMs;

    internal bool IsTracking => tracking;
    internal long IdleSinceMs => idleSinceMs;
    internal long LastObservedFrameMs => lastObservedFrameMs;
    internal long CooldownUntilMs => cooldownUntilMs;

    internal void Reset()
    {
        tracking = false;
        trackedPath = "";
        idleSinceMs = -1;
        lastObservedFrameMs = -1;
        lastTimeoutMinutes = 0;
    }

    internal void NoteDisconnectFailed(long nowMs)
    {
        long backoff = nowMs + FailureBackoffMs;
        if (backoff > cooldownUntilMs) cooldownUntilMs = backoff;
        if (tracking) idleSinceMs = nowMs;
    }

    internal bool OnFrameObserved(Frame f, string devicePath, bool isBluetooth, int timeoutMinutes, long nowMs)
    {
        int mins = NormalizeMinutes(timeoutMinutes);
        if (mins <= 0 || !isBluetooth || string.IsNullOrWhiteSpace(devicePath))
        {
            Reset();
            return false;
        }

        if (!tracking || !devicePath.Equals(trackedPath, StringComparison.OrdinalIgnoreCase))
        {
            tracking = true;
            trackedPath = devicePath;
            lastTimeoutMinutes = mins;
            idleSinceMs = nowMs;
            lastObservedFrameMs = nowMs;
            return false;
        }

        if (mins != lastTimeoutMinutes)
        {
            lastTimeoutMinutes = mins;
            idleSinceMs = nowMs;
        }

        if (nowMs < lastObservedFrameMs || nowMs - lastObservedFrameMs > ObservationStaleMs)
        {
            idleSinceMs = nowMs;
        }
        lastObservedFrameMs = nowMs;

        if (HasUserActivity(f))
        {
            idleSinceMs = nowMs;
            return false;
        }

        long timeoutMs = mins * 60_000L;
        if (idleSinceMs >= 0 && nowMs - idleSinceMs >= timeoutMs && nowMs >= cooldownUntilMs)
        {
            cooldownUntilMs = nowMs + CooldownAfterTriggerMs;
            idleSinceMs = nowMs;
            return true;
        }
        return false;
    }

    internal bool OnTick(bool connected, bool isBluetooth, string devicePath, bool canObserveInput, int timeoutMinutes, long nowMs)
    {
        int mins = NormalizeMinutes(timeoutMinutes);
        if (!connected || !isBluetooth || mins <= 0 || !canObserveInput || string.IsNullOrWhiteSpace(devicePath))
        {
            Reset();
            return false;
        }

        if (!tracking || !devicePath.Equals(trackedPath, StringComparison.OrdinalIgnoreCase))
            return false;

        if (mins != lastTimeoutMinutes)
        {
            lastTimeoutMinutes = mins;
            idleSinceMs = nowMs;
            return false;
        }

        if (lastObservedFrameMs < 0 || nowMs < lastObservedFrameMs || nowMs - lastObservedFrameMs > ObservationStaleMs)
        {
            Reset();
            return false;
        }

        long timeoutMs = mins * 60_000L;
        if (idleSinceMs >= 0 && nowMs - idleSinceMs >= timeoutMs && nowMs >= cooldownUntilMs)
        {
            cooldownUntilMs = nowMs + CooldownAfterTriggerMs;
            idleSinceMs = nowMs;
            return true;
        }
        return false;
    }
}
