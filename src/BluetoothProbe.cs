using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DualFusion;

internal enum BluetoothRadioState
{
    Unknown = 0,
    NoAdapter = 1,
    Off = 2,
    On = 3
}

internal readonly record struct BluetoothProbeResult(
    BluetoothRadioState Radio,
    bool HasPairedDualSense,
    bool PairedConnected,
    string PairedName = "",
    bool PairedIsEdge = false
)
{
    internal static readonly BluetoothProbeResult Unknown = new(BluetoothRadioState.Unknown, false, false);
}

// Lightweight read-only Win32 Bluetooth adapter & paired DualSense/Edge probe.
// Uses only BluetoothAPIs.dll + cfgmgr32.dll + setupapi.dll (zero WinRT radio writes,
// zero in-app pairing APIs, 100% safe on Win10/11 and Microsoft Store MSIX packages).
internal static class BluetoothProbe
{
    const uint CmGetIdListFilterEnumerator = 0x00000001;
    const int CrBufferSmall = 0x1A;
    const uint DigcfPresent = 0x00000002;
    static readonly Guid GuidDevClassBluetooth = new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974");

    [StructLayout(LayoutKind.Sequential)]
    internal struct BluetoothFindRadioParams
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BluetoothDeviceSearchParams
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public nint hRadio;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct BluetoothDeviceInfo
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SystemTime stLastSeen;
        public SystemTime stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BluetoothRadioInfo
    {
        public uint dwSize;
        public ulong address;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
        public uint ulClassofDevice;
        public ushort lmpSubversion;
        public ushort manufacturer;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern nint BluetoothFindFirstRadio(ref BluetoothFindRadioParams pbtfrp, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern uint BluetoothGetRadioInfo(nint hRadio, ref BluetoothRadioInfo pRadioInfo);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextRadio(nint hFind, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindRadioClose(nint hFind);

    // Lightweight read-only query for the primary Bluetooth adapter name (e.g. for DebugReport diagnostics).
    internal static string GetPrimaryRadioName()
    {
        try
        {
            var findParams = new BluetoothFindRadioParams { dwSize = (uint)Marshal.SizeOf<BluetoothFindRadioParams>() };
            nint hFind = BluetoothFindFirstRadio(ref findParams, out nint hRadio);
            if (hFind == 0) return "";
            try
            {
                if (hRadio == 0) return "";
                try
                {
                    var info = new BluetoothRadioInfo { dwSize = (uint)Marshal.SizeOf<BluetoothRadioInfo>() };
                    if (BluetoothGetRadioInfo(hRadio, ref info) == 0 && !string.IsNullOrWhiteSpace(info.szName))
                        return info.szName.Trim();
                }
                finally
                {
                    CloseHandle(hRadio);
                }
            }
            finally
            {
                BluetoothFindRadioClose(hFind);
            }
        }
        catch { }
        return "";
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothIsConnectable(nint hRadio);

    [DllImport("BluetoothAPIs.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint BluetoothFindFirstDevice(ref BluetoothDeviceSearchParams pbtsp, ref BluetoothDeviceInfo pbtdi);

    [DllImport("BluetoothAPIs.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextDevice(nint hFind, ref BluetoothDeviceInfo pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindDeviceClose(nint hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint hObject);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, nint hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiEnumDeviceInfo(nint deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    internal static int DeviceInfoStructSize => Marshal.SizeOf<BluetoothDeviceInfo>();
    internal static int SearchParamsStructSize => Marshal.SizeOf<BluetoothDeviceSearchParams>();

    internal static string FormatMacHex(ulong btAddress) =>
        (btAddress & 0xFFFFFFFFFFFFUL).ToString("X12");

    // Strictly matches Sony DualSense (VID 054C / PID 0CE6) and DualSense Edge (PID 0DF2).
    // Rejects contradictory explicit VID/PID hardware IDs instead of falling back to friendly name.
    internal static bool MatchDualSense(string? name, string? deviceId, out bool isEdge)
    {
        isEdge = false;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            string upper = deviceId.ToUpperInvariant();
            bool hasAnyVid = upper.Contains("VID_", StringComparison.Ordinal)
                || upper.Contains("VID&", StringComparison.Ordinal);
            bool hasAnyPid = upper.Contains("PID_", StringComparison.Ordinal)
                || upper.Contains("PID&", StringComparison.Ordinal);
            bool sony = upper.Contains("VID_054C", StringComparison.Ordinal)
                || upper.Contains("VID&0002054C", StringComparison.Ordinal)
                || upper.Contains("VID&01054C", StringComparison.Ordinal)
                || upper.Contains("VID&02054C", StringComparison.Ordinal)
                || upper.Contains("054C_PID", StringComparison.Ordinal)
                || upper.Contains("054C&PID", StringComparison.Ordinal);

            if (sony)
            {
                if (upper.Contains("PID_0DF2", StringComparison.Ordinal)
                    || upper.Contains("PID&0DF2", StringComparison.Ordinal)
                    || upper.Contains("PID&00000DF2", StringComparison.Ordinal))
                {
                    isEdge = true;
                    return true;
                }
                if (upper.Contains("PID_0CE6", StringComparison.Ordinal)
                    || upper.Contains("PID&0CE6", StringComparison.Ordinal)
                    || upper.Contains("PID&00000CE6", StringComparison.Ordinal))
                {
                    isEdge = false;
                    return true;
                }
                // Explicit Sony PID that is NOT DualSense/Edge (e.g., DS4 05C4/09CC or headphones): reject!
                if (hasAnyPid) return false;
            }
            else if (hasAnyVid && hasAnyPid)
            {
                // Explicit non-Sony hardware VID+PID: reject!
                return false;
            }
        }
        if (!string.IsNullOrWhiteSpace(name) && name.Contains("DualSense", StringComparison.OrdinalIgnoreCase))
        {
            isEdge = name.Contains("Edge", StringComparison.OrdinalIgnoreCase);
            return true;
        }
        return false;
    }

    internal static void OpenWindowsSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("打开蓝牙设置失败：" + ex.Message); }
    }

    internal static BluetoothRadioState ResolveRadioState(bool anyConnectable, bool sawAnyRadio, bool? hasPresentDevice)
    {
        if (anyConnectable) return BluetoothRadioState.On;
        if (sawAnyRadio) return BluetoothRadioState.Off;
        return hasPresentDevice switch
        {
            true => BluetoothRadioState.Off,
            false => BluetoothRadioState.NoAdapter,
            null => BluetoothRadioState.Unknown
        };
    }

    internal static BluetoothProbeResult Probe()
    {
        try
        {
            var (anyConnectable, sawAnyRadio) = InspectRadios();
            if (!anyConnectable)
            {
                bool? present = sawAnyRadio ? true : HasPresentBluetoothDevice();
                var state = ResolveRadioState(anyConnectable, sawAnyRadio, present);
                return state == BluetoothRadioState.Unknown
                    ? BluetoothProbeResult.Unknown
                    : new BluetoothProbeResult(state, false, false);
            }

            var bthIds = EnumerateBthEnumIds();
            var (hasPaired, connected, name, isEdge) = FindPairedDualSense(bthIds);
            return new BluetoothProbeResult(BluetoothRadioState.On, hasPaired, connected, name, isEdge);
        }
        catch
        {
            return BluetoothProbeResult.Unknown;
        }
    }

    static (bool AnyConnectable, bool SawAnyRadio) InspectRadios()
    {
        try
        {
            var p = new BluetoothFindRadioParams { dwSize = (uint)Marshal.SizeOf<BluetoothFindRadioParams>() };
            nint hFind = BluetoothFindFirstRadio(ref p, out nint hRadio);
            if (hFind == 0) return (false, false);
            bool sawAny = false;
            bool anyConnectable = false;
            try
            {
                do
                {
                    if (hRadio != 0)
                    {
                        sawAny = true;
                        try
                        {
                            if (!anyConnectable && BluetoothIsConnectable(hRadio))
                                anyConnectable = true;
                        }
                        finally { CloseHandle(hRadio); }
                    }
                }
                while (BluetoothFindNextRadio(hFind, out hRadio));
                return (anyConnectable, sawAny);
            }
            finally { BluetoothFindRadioClose(hFind); }
        }
        catch { return (false, false); }
    }

    static bool? HasPresentBluetoothDevice()
    {
        try
        {
            Guid cls = GuidDevClassBluetooth;
            nint set = SetupDiGetClassDevsW(ref cls, null, 0, DigcfPresent);
            if (set == 0 || set == -1) return null;
            try
            {
                var info = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                return SetupDiEnumDeviceInfo(set, 0, ref info);
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch { return null; }
    }

    static (bool HasPaired, bool Connected, string Name, bool IsEdge) FindPairedDualSense(string[] bthIds)
    {
        try
        {
            var search = new BluetoothDeviceSearchParams
            {
                dwSize = (uint)Marshal.SizeOf<BluetoothDeviceSearchParams>(),
                fReturnAuthenticated = true,
                fReturnRemembered = true,
                fReturnUnknown = false,
                fReturnConnected = true,
                fIssueInquiry = false,
                cTimeoutMultiplier = 0,
                hRadio = 0
            };
            var info = new BluetoothDeviceInfo { dwSize = (uint)Marshal.SizeOf<BluetoothDeviceInfo>() };
            nint hFind = BluetoothFindFirstDevice(ref search, ref info);
            if (hFind == 0) return (false, false, "", false);

            (bool HasPaired, bool Connected, string Name, bool IsEdge) fallback = (false, false, "", false);
            try
            {
                do
                {
                    if (!info.fRemembered && !info.fAuthenticated && !info.fConnected)
                        continue;
                    string mac = FormatMacHex(info.Address);
                    bool matched = false;
                    bool isEdge = false;
                    bool sawExplicitHardwareId = false;

                    // Inspect ALL BTHENUM nodes matching this MAC and prioritize explicit VID/PID IDs.
                    for (int i = 0; i < bthIds.Length; i++)
                    {
                        string id = bthIds[i];
                        if (!id.Contains(mac, StringComparison.OrdinalIgnoreCase)) continue;
                        bool hasHw = id.Contains("VID", StringComparison.OrdinalIgnoreCase) && id.Contains("PID", StringComparison.OrdinalIgnoreCase);
                        if (hasHw) sawExplicitHardwareId = true;
                        if (MatchDualSense(null, id, out bool edgeFromId))
                        {
                            matched = true;
                            isEdge = edgeFromId;
                            break;
                        }
                    }

                    if (!matched && !sawExplicitHardwareId)
                        matched = MatchDualSense(info.szName, null, out isEdge);

                    if (matched)
                    {
                        string name = string.IsNullOrWhiteSpace(info.szName)
                            ? (isEdge ? "DualSense Edge" : "DualSense")
                            : info.szName;
                        if (info.fConnected) return (true, true, name, isEdge);
                        if (!fallback.HasPaired) fallback = (true, false, name, isEdge);
                    }
                    info.dwSize = (uint)Marshal.SizeOf<BluetoothDeviceInfo>();
                }
                while (BluetoothFindNextDevice(hFind, ref info));
            }
            finally { BluetoothFindDeviceClose(hFind); }
            return fallback;
        }
        catch { return (false, false, "", false); }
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
