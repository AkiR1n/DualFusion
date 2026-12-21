using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DualFusion;

internal static class OobePolicy
{
    internal static bool ShouldShow(bool oobeCompleted, bool connected, bool paused) =>
        !oobeCompleted && !connected && !paused;

    internal static bool ShouldGraduate(bool oobeCompleted, bool connected) =>
        !oobeCompleted && connected;

    // Fresh install (neither general.json nor profiles.json) => false (show OOBE).
    // Existing users upgrading from earlier versions (legacy general.json lacking OobeCompleted,
    // or existing profiles.json without general.json) => true (never disturb veterans).
    internal static bool ResolveInitialCompleted(bool generalFileExists, bool profilesFileExists, bool? jsonOobeCompleted) =>
        generalFileExists ? (jsonOobeCompleted ?? true) : profilesFileExists;
}

internal enum BtEnvStatus
{
    Unknown = 0,
    NoAdapter = 1,
    RadioOff = 2,
    PairedDualSense = 3,
    ReadyToPair = 4
}

internal readonly record struct BtEnvironmentSnapshot(
    BtEnvStatus Status,
    bool HasEdgePaired = false,
    int PairedCount = 0);

internal readonly record struct PairedBtEntry(
    string MacHex,
    string Name,
    bool Remembered,
    bool Authenticated,
    bool Connected);

internal static class BtDeviceMatcher
{
    internal static bool IsBluetoothAdapterDeviceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        string id = instanceId.Trim().ToUpperInvariant();
        if (Reports.IsVirtualBusId(id)) return false;
        if (id.StartsWith(@"BTHENUM\", StringComparison.Ordinal) ||
            id.StartsWith(@"BTHLE\", StringComparison.Ordinal) ||
            id.StartsWith(@"BTHLEDEVICE\", StringComparison.Ordinal))
            return false;
        return id.Contains('\\');
    }

    internal static bool IsDualSenseBtName(string? name, out bool isEdge)
    {
        isEdge = false;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)) return false;
        isEdge = name.Contains("Edge", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    internal static bool TryParseBthenumVidPid(string? instanceId, out string vid4, out string pid4, out string macHex)
    {
        vid4 = "";
        pid4 = "";
        macHex = "";
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        string id = instanceId.Trim().ToUpperInvariant();
        if (!id.StartsWith(@"BTHENUM\", StringComparison.Ordinal) || Reports.IsVirtualBusId(id))
            return false;

        vid4 = ExtractHexToken(id, "VID&", "VID_", 4);
        pid4 = ExtractHexToken(id, "PID&", "PID_", 4);
        macHex = ExtractMacHex(id);
        return vid4.Length == 4 && pid4.Length == 4;
    }

    internal static bool TryMatchDualSenseBthenumId(string? instanceId, out bool isEdge, out string macHex)
    {
        isEdge = false;
        macHex = "";
        if (!TryParseBthenumVidPid(instanceId, out string vid4, out string pid4, out macHex))
            return false;
        if (vid4 != "054C") return false;
        if (pid4 == "0CE6") { isEdge = false; return true; }
        if (pid4 == "0DF2") { isEdge = true; return true; }
        return false;
    }

    internal static bool TryMatchNonDualSenseSonyBthenumId(string? instanceId, out string macHex)
    {
        macHex = "";
        if (!TryParseBthenumVidPid(instanceId, out string vid4, out string pid4, out macHex))
            return false;
        return vid4 == "054C" && pid4 is not ("0CE6" or "0DF2");
    }

    internal static BtEnvironmentSnapshot ClassifyEnvironment(
        bool hasActiveRadio,
        bool hasBluetoothAdapter,
        IReadOnlyList<PairedBtEntry> pairedDevices,
        IReadOnlyList<string> bthenumIds)
    {
        if (!hasActiveRadio)
            return new BtEnvironmentSnapshot(hasBluetoothAdapter ? BtEnvStatus.RadioOff : BtEnvStatus.NoAdapter);

        var dualSenseMacs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var nonDualSenseSonyMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < bthenumIds.Count; i++)
        {
            string id = bthenumIds[i];
            if (TryMatchDualSenseBthenumId(id, out bool bthEdge, out string dsMac) && dsMac.Length == 12)
            {
                if (!dualSenseMacs.TryGetValue(dsMac, out bool prevEdge) || bthEdge)
                    dualSenseMacs[dsMac] = prevEdge || bthEdge;
            }
            else if (TryMatchNonDualSenseSonyBthenumId(id, out string otherMac) && otherMac.Length == 12)
            {
                nonDualSenseSonyMacs.Add(otherMac);
            }
        }

        var matchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasEdge = false;

        for (int i = 0; i < pairedDevices.Count; i++)
        {
            var dev = pairedDevices[i];
            if (!dev.Remembered && !dev.Authenticated && !dev.Connected) continue;

            string mac = NormalizeMac(dev.MacHex);
            if (mac.Length == 12 && nonDualSenseSonyMacs.Contains(mac))
                continue;

            bool bthEdge = false;
            bool matchedByBth = mac.Length == 12 && dualSenseMacs.TryGetValue(mac, out bthEdge);
            bool matchedByName = IsDualSenseBtName(dev.Name, out bool nameEdge);
            if (!matchedByBth && !matchedByName) continue;

            string key = mac.Length == 12 ? mac : ("NAME:" + dev.Name.Trim());
            matchedKeys.Add(key);
            if ((matchedByBth && bthEdge) || (matchedByName && nameEdge))
                hasEdge = true;
        }

        if (matchedKeys.Count > 0)
            return new BtEnvironmentSnapshot(BtEnvStatus.PairedDualSense, HasEdgePaired: hasEdge, PairedCount: matchedKeys.Count);

        return new BtEnvironmentSnapshot(BtEnvStatus.ReadyToPair);
    }

    internal static string NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return "";
        Span<char> buf = stackalloc char[12];
        int n = 0;
        foreach (char c in mac)
        {
            if (Uri.IsHexDigit(c))
            {
                if (n >= 12) return "";
                buf[n++] = char.ToUpperInvariant(c);
            }
        }
        return n == 12 ? new string(buf) : "";
    }

    static string ExtractHexToken(string upper, string prefixA, string prefixB, int tailLen)
    {
        int idx = upper.IndexOf(prefixA, StringComparison.Ordinal);
        int pLen = prefixA.Length;
        if (idx < 0)
        {
            idx = upper.IndexOf(prefixB, StringComparison.Ordinal);
            pLen = prefixB.Length;
        }
        if (idx < 0) return "";
        int start = idx + pLen;
        int end = start;
        while (end < upper.Length && Uri.IsHexDigit(upper[end])) end++;
        int len = end - start;
        if (len < tailLen) return "";
        return upper.Substring(end - tailLen, tailLen);
    }

    static string ExtractMacHex(string upper)
    {
        // Prefer trailing instance segment after last '\' (e.g. A&26AF450F&0&D42F4B267F64_C00000000 or BLUETOOTHDEVICE_D42F4B267F64).
        int slash = upper.LastIndexOf('\\');
        string tail = slash >= 0 ? upper[(slash + 1)..] : upper;
        string mac = FindLast12HexSegment(tail);
        if (mac.Length == 12) return mac;
        return FindLast12HexSegment(upper);
    }

    static string FindLast12HexSegment(string s)
    {
        int i = s.Length - 1;
        while (i >= 0)
        {
            if (!Uri.IsHexDigit(s[i])) { i--; continue; }
            int end = i + 1;
            while (i >= 0 && Uri.IsHexDigit(s[i])) i--;
            int start = i + 1;
            if (end - start == 12)
            {
                string cand = s.Substring(start, 12);
                if (cand != "000000000000") return cand;
            }
        }
        return "";
    }
}

// Pure Win32 read-only Bluetooth status probe (BluetoothAPIs.dll + cfgmgr32.dll).
// Zero WinRT DeviceWatcher / Custom.PairAsync dependencies and zero extra MSIX capabilities.
internal static class BtEnvironmentProbe
{
    const string BluetoothClassGuid = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";
    const uint CmGetIdListFilterEnumerator = 0x00000001u;
    const uint CmGetIdListFilterPresent = 0x00000100u;
    const uint CmGetIdListFilterClass = 0x00000200u;

    [StructLayout(LayoutKind.Sequential)]
    internal struct BluetoothFindRadioParams
    {
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BluetoothDeviceSearchParams
    {
        public uint Size;
        public int ReturnAuthenticated;
        public int ReturnRemembered;
        public int ReturnUnknown;
        public int ReturnConnected;
        public int IssueInquiry;
        public byte TimeoutMultiplier;
        public nint Radio;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct BluetoothDeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint ClassOfDevice;
        public int Connected;
        public int Remembered;
        public int Authenticated;
        public SystemTime LastSeen;
        public SystemTime LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string Name;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern nint BluetoothFindFirstRadio(ref BluetoothFindRadioParams pbtfrp, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextRadio(nint hFind, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindRadioClose(nint hFind);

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
    static extern bool CloseHandle(nint handle);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    internal static BtEnvironmentSnapshot Inspect()
    {
        try
        {
            var radioHandles = new List<nint>(2);
            bool hasActiveRadio = false;
            try
            {
                var radioParams = new BluetoothFindRadioParams { Size = (uint)Marshal.SizeOf<BluetoothFindRadioParams>() };
                nint hFind = BluetoothFindFirstRadio(ref radioParams, out nint hRadio);
                if (hFind != 0)
                {
                    try
                    {
                        do
                        {
                            if (hRadio != 0)
                            {
                                radioHandles.Add(hRadio);
                                if (BluetoothIsConnectable(hRadio))
                                    hasActiveRadio = true;
                            }
                        } while (BluetoothFindNextRadio(hFind, out hRadio));
                    }
                    finally
                    {
                        BluetoothFindRadioClose(hFind);
                    }
                }

                bool hasBluetoothAdapter = radioHandles.Count > 0;
                if (!hasBluetoothAdapter)
                {
                    var classIds = EnumerateDeviceIds(BluetoothClassGuid, CmGetIdListFilterClass | CmGetIdListFilterPresent);
                    for (int i = 0; i < classIds.Count; i++)
                    {
                        if (BtDeviceMatcher.IsBluetoothAdapterDeviceId(classIds[i]))
                        {
                            hasBluetoothAdapter = true;
                            break;
                        }
                    }
                }

                if (!hasActiveRadio)
                    return new BtEnvironmentSnapshot(hasBluetoothAdapter ? BtEnvStatus.RadioOff : BtEnvStatus.NoAdapter);

                var paired = new List<PairedBtEntry>(8);
                var search = new BluetoothDeviceSearchParams
                {
                    Size = (uint)Marshal.SizeOf<BluetoothDeviceSearchParams>(),
                    ReturnAuthenticated = 1,
                    ReturnRemembered = 1,
                    ReturnUnknown = 0,
                    ReturnConnected = 1,
                    IssueInquiry = 0,
                    TimeoutMultiplier = 0,
                    Radio = 0
                };
                var info = new BluetoothDeviceInfo
                {
                    Size = (uint)Marshal.SizeOf<BluetoothDeviceInfo>(),
                    Name = ""
                };
                nint devFind = BluetoothFindFirstDevice(ref search, ref info);
                if (devFind != 0)
                {
                    try
                    {
                        do
                        {
                            paired.Add(new PairedBtEntry(
                                MacHex: info.Address != 0 ? (info.Address & 0xFFFFFFFFFFFFUL).ToString("X12") : "",
                                Name: info.Name ?? "",
                                Remembered: info.Remembered != 0,
                                Authenticated: info.Authenticated != 0,
                                Connected: info.Connected != 0));
                            info.Size = (uint)Marshal.SizeOf<BluetoothDeviceInfo>();
                        } while (BluetoothFindNextDevice(devFind, ref info));
                    }
                    finally
                    {
                        BluetoothFindDeviceClose(devFind);
                    }
                }

                var bthenumIds = EnumerateDeviceIds("BTHENUM", CmGetIdListFilterEnumerator);
                return BtDeviceMatcher.ClassifyEnvironment(hasActiveRadio, hasBluetoothAdapter, paired, bthenumIds);
            }
            finally
            {
                for (int i = 0; i < radioHandles.Count; i++)
                    CloseHandle(radioHandles[i]);
            }
        }
        catch
        {
            return new BtEnvironmentSnapshot(BtEnvStatus.Unknown);
        }
    }

    internal static void OpenBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write("打开系统蓝牙设置失败：" + ex.Message);
        }
    }

    static List<string> EnumerateDeviceIds(string filter, uint flags)
    {
        var result = new List<string>();
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, filter, flags) != 0 || len <= 1 || len > 1_048_576)
                return result;
            var buf = new char[len];
            if (CM_Get_Device_ID_ListW(filter, buf, len, flags) != 0)
                return result;

            int start = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] != '\0') continue;
                if (i == start) break; // double-NUL terminator
                result.Add(new string(buf, start, i - start));
                start = i + 1;
            }
        }
        catch { }
        return result;
    }
}

internal enum BtFullSetupAction
{
    Ready = 0,
    InstallInPlace = 1,
    SingleUacBootstrap = 2,
    StoreGuide = 3
}

internal readonly record struct BtFullSetupPlan(
    BtFullSetupAction Action,
    bool NeedsUsbipInstall,
    bool NeedsUac,
    bool NeedsAdminNote = false);

internal static class BtFullSetupPlanner
{
    internal static BtFullSetupPlan Plan(bool isStoreBuild, bool isElevated, bool isUsbipInstalled)
    {
        if (isStoreBuild)
        {
            return isUsbipInstalled
                ? new BtFullSetupPlan(BtFullSetupAction.Ready, NeedsUsbipInstall: false, NeedsUac: false, NeedsAdminNote: !isElevated)
                : new BtFullSetupPlan(BtFullSetupAction.StoreGuide, NeedsUsbipInstall: true, NeedsUac: false);
        }

        if (!isElevated)
            return new BtFullSetupPlan(BtFullSetupAction.SingleUacBootstrap, NeedsUsbipInstall: !isUsbipInstalled, NeedsUac: true);

        if (!isUsbipInstalled)
            return new BtFullSetupPlan(BtFullSetupAction.InstallInPlace, NeedsUsbipInstall: true, NeedsUac: false);

        return new BtFullSetupPlan(BtFullSetupAction.Ready, NeedsUsbipInstall: false, NeedsUac: false);
    }
}

internal readonly record struct BtFullLaunchArgs(
    Guid Ticket,
    int Pid,
    string UserSid,
    bool InstallUsbip,
    int ProfileIndex,
    bool RememberAdmin)
{
    internal const string CommandFlag = "--enable-bt-full";

    internal static string Format(Guid ticket, int pid, string userSid, bool installUsbip, int profileIndex, bool rememberAdmin)
    {
        if (ticket == Guid.Empty) throw new ArgumentException("Ticket must not be empty.", nameof(ticket));
        if (pid <= 0) throw new ArgumentOutOfRangeException(nameof(pid));
        if (!IsValidSid(userSid)) throw new ArgumentException("Invalid Windows SID.", nameof(userSid));
        int safeIdx = Math.Max(0, profileIndex);
        return $"{CommandFlag} {ticket:N} {pid} {userSid}"
            + (installUsbip ? " --install-usbip" : "")
            + (safeIdx > 0 ? $" --profile-index {safeIdx}" : "")
            + (rememberAdmin ? " --remember-admin" : "");
    }

    internal static bool TryParse(string[] args, out BtFullLaunchArgs parsed, out string error)
    {
        parsed = default;
        error = "";
        if (args == null || args.Length == 0) { error = "Empty args."; return false; }

        int flagIdx = args[0] == CommandFlag ? 0 : (args.Length > 1 && args[1] == CommandFlag ? 1 : -1);
        if (flagIdx < 0) { error = "Missing command flag."; return false; }
        if (args.Length < flagIdx + 4) { error = "Missing required bootstrap arguments."; return false; }

        if (!Guid.TryParseExact(args[flagIdx + 1], "N", out var ticket) || ticket == Guid.Empty)
        {
            error = "Invalid ticket.";
            return false;
        }
        if (!int.TryParse(args[flagIdx + 2], out int pid) || pid <= 0)
        {
            error = "Invalid process ID.";
            return false;
        }
        string sid = args[flagIdx + 3];
        if (!IsValidSid(sid))
        {
            error = "Invalid Windows account SID.";
            return false;
        }

        bool installUsbip = false;
        int profileIndex = 0;
        bool rememberAdmin = false;
        for (int i = flagIdx + 4; i < args.Length; i++)
        {
            string tok = args[i];
            if (tok == "--install-usbip")
            {
                installUsbip = true;
            }
            else if (tok == "--remember-admin")
            {
                rememberAdmin = true;
            }
            else if (tok == "--profile-index")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int idx) || idx < 0)
                {
                    error = "Invalid profile index.";
                    return false;
                }
                profileIndex = idx;
                i++;
            }
            else
            {
                error = "Unknown bootstrap flag: " + tok;
                return false;
            }
        }

        parsed = new BtFullLaunchArgs(ticket, pid, sid, installUsbip, profileIndex, rememberAdmin);
        return true;
    }

    static bool IsValidSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || !sid.StartsWith("S-1-", StringComparison.Ordinal) || sid.Length > 128)
            return false;
        for (int i = 0; i < sid.Length; i++)
        {
            char c = sid[i];
            if (c is not ((>= '0' and <= '9') or '-' or 'S'))
                return false;
        }
        return true;
    }
}
