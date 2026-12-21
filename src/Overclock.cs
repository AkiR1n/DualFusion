using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DualFusion;

internal sealed record OverclockHealth(
    bool DriverFileExists,
    bool DriverIsNoPatch,
    bool ServiceInstalled,
    bool ServiceRunning,
    bool MemoryIntegrityOn,
    bool DualSenseUsbFound,
    bool DualSenseEdgeFound,
    bool FilterEnabled,
    int ConfiguredInterval,
    int TargetDeviceCount,
    int OtherFilteredDeviceCount,
    string Summary);

internal static class Overclock
{
    internal const string ServiceName = "hidusbf";
    // DualSense (PID 0CE6) enumerates as a USB 2.0 High-Speed composite device (stock bInterval=6 -> 2^5 * 125us = 4ms = 250Hz).
    // Setting bInterval=4 yields 2^(4-1) * 125us = 1.000ms = exact 1000Hz without wasting 8x interrupts at 8000Hz (bInterval=1).
    internal const uint TargetInterval1000Hz = 4;
    internal const string NoPatchSha256 = "2F82CDEB36BDAA42EA1933A9B11F3B8E1BDB28E6D3E3DA7E65B4631B3375412D";
    static string SystemDriverPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "hidusbf.sys");
    static string BundledDriverPath => Path.Combine(AppContext.BaseDirectory, "drivers", "hidusbf.sys");

    const uint DigcfPresent = 0x00000002;
    const uint DigcfAllClasses = 0x00000004;
    const uint SpdrpService = 0x00000004;
    const uint SpdrpLowerFilters = 0x00000012;
    const uint DicsFlagGlobal = 0x00000001;
    const uint DicsFlagConfigSpecific = 0x00000002;
    const uint DiregDrv = 0x00000002;
    const uint DifPropertyChange = 0x00000012;
    const uint DicsEnable = 0x00000001;
    const uint DicsDisable = 0x00000002;
    const uint DicsPropChange = 0x00000003;
    internal const uint DnNeedRestart = 0x00000100;
    const uint DnHasProblem = 0x00000400;
    const uint KeyRead = 0x00020019;
    const uint KeyReadWrite = 0x0002001F;
    const uint RegDword = 4;
    const uint RegMultiSz = 7;

    const uint ScManagerConnect = 0x0001;
    const uint ScManagerAllAccess = 0x000F003F;
    const uint ServiceQueryStatus = 0x0004;
    const uint ServiceAllAccess = 0x000F01FF;
    const uint ServiceKernelDriver = 0x00000001;
    const uint ServiceDemandStart = 0x00000003;
    const uint ServiceErrorNormal = 0x00000001;
    const uint ServiceControlStop = 0x00000001;
    const uint MovefileDelayUntilReboot = 0x00000004;
    static readonly nint InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SpClassInstallHeader
    {
        public uint CbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SpPropChangeParams
    {
        public SpClassInstallHeader ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus
    {
        public uint Type, State, Controls, Exit, Specific, Check, Wait;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SetupDiGetClassDevsW(nint classGuid, string? enumerator, nint hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiDestroyDeviceInfoList(nint devInfoSet);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiEnumDeviceInfo(nint devInfoSet, uint memberIndex, ref SpDevInfoData devInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiGetDeviceInstanceIdW(nint devInfoSet, ref SpDevInfoData devInfoData, char[]? buffer, uint bufferChars, out uint requiredChars);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(nint devInfoSet, ref SpDevInfoData devInfoData, uint property, out uint regDataType, byte[]? buffer, uint bufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(nint devInfoSet, ref SpDevInfoData devInfoData, uint property, byte[]? buffer, uint bufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern nint SetupDiOpenDevRegKey(nint devInfoSet, ref SpDevInfoData devInfoData, uint scope, uint hwProfile, uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiSetClassInstallParamsW(nint devInfoSet, ref SpDevInfoData devInfoData, ref SpPropChangeParams classInstallParams, uint classInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiCallClassInstaller(uint installFunction, nint devInfoSet, ref SpDevInfoData devInfoData);

    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegQueryValueExW(nint hKey, string valueName, nint reserved, out uint type, out uint data, ref uint dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegSetValueExW(nint hKey, string valueName, uint reserved, uint type, ref uint data, uint dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegDeleteValueW(nint hKey, string valueName);

    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(nint hKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenServiceW(nint scm, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateServiceW(
        nint scm, string name, string displayName, uint access,
        uint serviceType, uint startType, uint errorControl, string binaryPath,
        string? loadOrderGroup, nint tagId, string? dependencies, string? serviceStartName, string? password);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool StartServiceW(nint service, uint numArgs, nint args);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ControlService(nint service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryServiceStatus(nint service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeleteService(nint service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseServiceHandle(nint handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MoveFileExW(string existingFileName, string? newFileName, uint flags);

    // ---- Pure Helpers (tested in --test) ----

    // Target the parent USB Composite Device (usbccgp) so hidusbf sits between usbccgp and USBHUB3
    // where real URB_FUNCTION_SELECT_CONFIGURATION packets pass. hidusbf.sys only rewrites Interrupt
    // endpoints (bmAttributes & 3 == 3), leaving Isochronous 4ch audio endpoints completely untouched.
    internal static bool IsDualSenseUsbTarget(string instanceId, string service) =>
        instanceId.StartsWith(@"USB\VID_054C&PID_0CE6\", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(service, "usbccgp", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDualSenseAnyUsb(string instanceId) =>
        instanceId.StartsWith(@"USB\VID_054C&PID_0CE6", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDualSenseEdgeUsb(string instanceId) =>
        instanceId.StartsWith(@"USB\VID_054C&PID_0DF2", StringComparison.OrdinalIgnoreCase);

    internal static string[] ParseMultiSz(byte[]? data)
    {
        if (data == null || data.Length < 2) return [];
        string text = Encoding.Unicode.GetString(data);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    internal static byte[]? EncodeMultiSz(string[] entries)
    {
        var cleaned = entries.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (cleaned.Length == 0) return null;
        return Encoding.Unicode.GetBytes(string.Join('\0', cleaned) + "\0\0");
    }

    internal static bool HasFilter(string[] filters, string name = ServiceName) =>
        filters.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));

    internal static string[] AddFilter(string[] filters, string name = ServiceName) =>
        HasFilter(filters, name) ? filters : [.. filters, name];

    internal static string[] RemoveFilter(string[] filters, string name = ServiceName) =>
        filters.Where(f => !string.Equals(f, name, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static bool DeviceNeedsReplug(uint devNodeStatus, uint cmResult, bool restartCallSucceeded) =>
        !restartCallSucceeded || (cmResult == 0 && (devNodeStatus & DnNeedRestart) != 0);

    internal static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static bool IsMemoryIntegrityEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
            return key?.GetValue("Enabled") is int v && v != 0;
        }
        catch { return false; }
    }

    // ---- Read-only Inspection (no Admin required) ----

    internal static OverclockHealth Inspect()
    {
        bool fileExists = File.Exists(SystemDriverPath);
        bool isNoPatch = false;
        if (fileExists)
        {
            try { isNoPatch = string.Equals(Sha256Of(SystemDriverPath), NoPatchSha256, StringComparison.OrdinalIgnoreCase); }
            catch { }
        }

        (bool svcInstalled, bool svcRunning) = QueryDriverService();
        bool hvci = IsMemoryIntegrityEnabled();

        bool dsFound = false, edgeFound = false, filterOn = false;
        int interval = 0, targetCount = 0, otherFiltered = 0;

        // Scan present USB devices for live DS5 / DSE status
        nint present = SetupDiGetClassDevsW(0, "USB", 0, DigcfAllClasses | DigcfPresent);
        if (present != InvalidHandle)
        {
            try
            {
                var dev = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(present, i, ref dev); i++)
                {
                    string id = GetInstanceId(present, ref dev);
                    if (!Reports.IsPhysicalInstanceId(id)) continue;
                    if (IsDualSenseEdgeUsb(id)) edgeFound = true;
                    string svc = GetStringProperty(present, ref dev, SpdrpService);
                    if (!IsDualSenseUsbTarget(id, svc)) continue;

                    dsFound = true;
                    targetCount++;
                    var filters = GetMultiSzProperty(present, ref dev, SpdrpLowerFilters);
                    int bInt = ReadDriverDword(present, ref dev, "bInterval");
                    if (HasFilter(filters))
                    {
                        filterOn = true;
                        if (bInt > 0) interval = bInt;
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(present); }
        }

        // Scan ALL USB devices (including unplugged) to count non-DualSense hidusbf users (mouse safety!)
        nint all = SetupDiGetClassDevsW(0, "USB", 0, DigcfAllClasses);
        if (all != InvalidHandle)
        {
            try
            {
                var dev = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(all, i, ref dev); i++)
                {
                    string id = GetInstanceId(all, ref dev);
                    if (IsDualSenseAnyUsb(id)) continue;
                    var filters = GetMultiSzProperty(all, ref dev, SpdrpLowerFilters);
                    if (HasFilter(filters)) otherFiltered++;
                }
            }
            finally { SetupDiDestroyDeviceInfoList(all); }
        }

        string summary;
        if (edgeFound && !dsFound)
            summary = L.T("DualSense Edge 有线原生即为 1000 Hz，无需超频。", "DualSense Edge runs natively at 1000 Hz over USB — no overclock needed.");
        else if (!dsFound)
            summary = L.T("未检测到 USB 连接的标准 DualSense（蓝牙模式原生支持高轮询率，仅 USB 有线需要 1000 Hz 超频）。", "No USB DualSense detected (Bluetooth runs at high polling natively; only wired USB needs 1000 Hz overclock).");
        else if (filterOn && interval > 0 && interval <= TargetInterval1000Hz && svcInstalled)
            summary = L.F("DualSense USB 1000 Hz 超频已开启（bInterval={0} · HVCI 内存完整性{1}）", "DualSense USB 1000 Hz active (bInterval={0} · HVCI {1})", interval, hvci ? L.T("已开启 · 兼容", "On · Compatible") : L.T("未开启", "Off"));
        else
            summary = L.F("检测到标准 DualSense USB（默认 250 Hz · HVCI 内存完整性{0}）", "Standard DualSense USB detected (stock 250 Hz · HVCI {0})", hvci ? L.T("已开启 · 免关闭支持", "On · Supported without disabling") : L.T("未开启", "Off"));

        return new OverclockHealth(
            fileExists, isNoPatch, svcInstalled, svcRunning, hvci,
            dsFound, edgeFound, filterOn && interval > 0 && interval <= TargetInterval1000Hz, interval,
            targetCount, otherFiltered, summary);
    }

    // ---- Enable 1000Hz (Admin required, HVCI-safe NoPatch + Auto-Rollback!) ----

    internal static string Enable1000Hz(Action? beforeRestart = null)
    {
        if (!VirtualSense.Elevated)
            throw new InvalidOperationException(L.T("需要管理员权限以配置 HIDUSBF NoPatch 过滤驱动。", "Administrator privileges are required to configure the HIDUSBF NoPatch filter."));

        EnsureNoPatchDriverInstalledAndVerified();

        nint set = SetupDiGetClassDevsW(0, "USB", 0, DigcfAllClasses | DigcfPresent);
        if (set == InvalidHandle)
            throw new IOException(L.T("无法枚举 USB 设备列表。", "Failed to enumerate USB devices."));

        var modified = new List<(SpDevInfoData Dev, string[] OldFilters, int OldInterval)>();
        try
        {
            var dev = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref dev); i++)
            {
                string id = GetInstanceId(set, ref dev);
                if (!Reports.IsPhysicalInstanceId(id)) continue;
                string svc = GetStringProperty(set, ref dev, SpdrpService);
                if (!IsDualSenseUsbTarget(id, svc)) continue;

                var oldFilters = GetMultiSzProperty(set, ref dev, SpdrpLowerFilters);
                int oldInterval = ReadDriverDword(set, ref dev, "bInterval");

                if (!WriteDriverDword(set, ref dev, "bInterval", TargetInterval1000Hz))
                    throw new IOException(L.F("无法写入设备驱动参数 bInterval（{0}）。", "Failed to write driver parameter bInterval ({0}).", id));

                var nextFilters = AddFilter(oldFilters);
                if (!SetMultiSzProperty(set, ref dev, SpdrpLowerFilters, nextFilters))
                {
                    RestoreDeviceEntry(set, ref dev, oldFilters, oldInterval);
                    throw new IOException(L.F("无法为 {0} 绑定 hidusbf 过滤驱动。", "Failed to attach hidusbf filter to {0}.", id));
                }
                modified.Add((dev, oldFilters, oldInterval));
            }

            if (modified.Count == 0)
                throw new InvalidOperationException(L.T("未找到通过 USB 连接的标准 DualSense 手柄。请使用 USB 线连接后再试。", "No wired DualSense found. Connect via USB and try again."));

            // Release DualFusion HID handle cleanly before PnP restart
            beforeRestart?.Invoke();
            Thread.Sleep(280);

            bool anyNeedReplug = false;
            for (int i = 0; i < modified.Count; i++)
            {
                var d = modified[i].Dev;
                if (!RestartDevice(set, ref d)) anyNeedReplug = true;
            }

            // Wait for USB composite re-enumeration and verify zero device problems (auto-rollback if blocked!)
            Thread.Sleep(750);
            foreach (var entry in modified)
            {
                uint cmRes = CM_Get_DevNode_Status(out uint status, out uint problem, entry.Dev.DevInst, 0);
                if (cmRes == 0 && (status & DnHasProblem) != 0)
                {
                    // Auto-rollback every modified DualSense immediately!
                    foreach (var rb in modified)
                    {
                        var d = rb.Dev;
                        RestoreDeviceEntry(set, ref d, rb.OldFilters, rb.OldInterval);
                        RestartDevice(set, ref d);
                    }
                    throw new IOException(L.F("系统阻止了超频滤镜加载（设备问题码 {0}），已自动回滚至默认 250 Hz 以保护手柄。", "Windows blocked the overclock filter (code {0}); automatically rolled back to stock 250 Hz.", problem));
                }
                if (DeviceNeedsReplug(status, cmRes, restartCallSucceeded: true)) anyNeedReplug = true;
            }

            return anyNeedReplug
                ? L.F("已为 {0} 台 DualSense 写入 1000 Hz 超频配置；因手柄正被系统占用，重新插拔一次 USB 线即可生效。", "Configured USB 1000 Hz overclock on {0} DualSense controller(s), but the device is busy — replug the USB cable once to apply.", modified.Count)
                : L.F("已为 {0} 台 DualSense 开启 USB 1000 Hz 超频（HIDUSBF NoPatch · HVCI 兼容）。", "Enabled USB 1000 Hz overclock on {0} DualSense controller(s) (HIDUSBF NoPatch · HVCI compatible).", modified.Count);
        }
        catch
        {
            foreach (var rb in modified)
            {
                try
                {
                    var d = rb.Dev;
                    RestoreDeviceEntry(set, ref d, rb.OldFilters, rb.OldInterval);
                }
                catch { }
            }
            throw;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    // ---- Restore Stock 250Hz across ALL DualSense USB ports (present + unplugged) ----

    internal static string RestoreDefault(Action? beforeRestart = null)
    {
        if (!VirtualSense.Elevated)
            throw new InvalidOperationException(L.T("需要管理员权限以恢复默认 USB 轮询率。", "Administrator privileges are required to restore stock USB polling rate."));

        int cleaned = 0;
        var restartIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        nint all = SetupDiGetClassDevsW(0, "USB", 0, DigcfAllClasses);
        if (all != InvalidHandle)
        {
            try
            {
                var dev = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(all, i, ref dev); i++)
                {
                    string id = GetInstanceId(all, ref dev);
                    if (!IsDualSenseAnyUsb(id)) continue;

                    var filters = GetMultiSzProperty(all, ref dev, SpdrpLowerFilters);
                    int bInt = ReadDriverDword(all, ref dev, "bInterval");
                    bool hadFilter = HasFilter(filters);
                    if (!hadFilter && bInt <= 0) continue;

                    if (hadFilter) SetMultiSzProperty(all, ref dev, SpdrpLowerFilters, RemoveFilter(filters));
                    if (bInt > 0) DeleteDriverValue(all, ref dev, "bInterval");
                    cleaned++;
                    restartIds.Add(id);
                }
            }
            finally { SetupDiDestroyDeviceInfoList(all); }
        }

        bool anyNeedReplug = false;
        if (restartIds.Count > 0)
        {
            beforeRestart?.Invoke();
            Thread.Sleep(280);

            nint present = SetupDiGetClassDevsW(0, "USB", 0, DigcfAllClasses | DigcfPresent);
            if (present != InvalidHandle)
            {
                try
                {
                    var parentTargets = new List<SpDevInfoData>();
                    var childTargets = new List<SpDevInfoData>();
                    var dev = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                    for (uint i = 0; SetupDiEnumDeviceInfo(present, i, ref dev); i++)
                    {
                        string id = GetInstanceId(present, ref dev);
                        if (!Reports.IsPhysicalInstanceId(id) || !restartIds.Contains(id)) continue;
                        string svc = GetStringProperty(present, ref dev, SpdrpService);
                        if (IsDualSenseUsbTarget(id, svc)) parentTargets.Add(dev);
                        else if (IsDualSenseAnyUsb(id)) childTargets.Add(dev);
                    }

                    // Prefer restarting parent usbccgp composite device (rebuilds all child HID/audio endpoints together).
                    // If a legacy tool only filtered a child interface (e.g. MI_03 HidUsb), restart those directly.
                    var targets = parentTargets.Count > 0 ? parentTargets : childTargets;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        var d = targets[i];
                        if (!RestartDevice(present, ref d)) anyNeedReplug = true;
                    }
                    if (targets.Count > 0)
                    {
                        Thread.Sleep(700);
                        for (int i = 0; i < targets.Count; i++)
                        {
                            uint cmRes = CM_Get_DevNode_Status(out uint st, out _, targets[i].DevInst, 0);
                            if (DeviceNeedsReplug(st, cmRes, restartCallSucceeded: true)) anyNeedReplug = true;
                        }
                    }
                }
                finally { SetupDiDestroyDeviceInfoList(present); }
            }
        }

        if (cleaned == 0)
            return L.T("DualSense 当前已处于默认 250 Hz 状态。", "DualSense is already at stock 250 Hz.");
        return anyNeedReplug
            ? L.T("已清除 DualSense 超频配置，但手柄正被系统占用，重新插拔一次 USB 线即可恢复 250 Hz。", "Cleared DualSense overclock config, but the controller is busy — replug the USB cable once to restore 250 Hz.")
            : L.F("已清除 {0} 条 DualSense 滤镜记录并恢复原生 250 Hz。", "Removed {0} DualSense filter entry(s) and restored stock 250 Hz.", cleaned);
    }

    // ---- Clean Uninstall (NEVER deletes service if another USB device like a mouse still uses hidusbf!) ----

    internal static string UninstallDriver(Action? beforeRestart = null)
    {
        if (!VirtualSense.Elevated)
            throw new InvalidOperationException(L.T("需要管理员权限以卸载超频驱动。", "Administrator privileges are required to uninstall the overclock driver."));

        RestoreDefault(beforeRestart);
        var health = Inspect();
        if (health.OtherFilteredDeviceCount > 0)
            return L.F("已恢复 DualSense 默认 250 Hz；检测到本机另有 {0} 台非手柄设备正在使用 hidusbf，已保留基础驱动服务以防影响其他外设。", "Restored DualSense to 250 Hz. Kept base hidusbf service because {0} other non-controller device(s) use it.", health.OtherFilteredDeviceCount);

        nint scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
                if (svc != 0)
                {
                    try
                    {
                        ControlService(svc, ServiceControlStop, out _);
                        DeleteService(svc);
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }

        bool pendingReboot = false;
        if (File.Exists(SystemDriverPath))
        {
            try { File.Delete(SystemDriverPath); }
            catch
            {
                MoveFileExW(SystemDriverPath, null, MovefileDelayUntilReboot);
                pendingReboot = true;
            }
        }

        return pendingReboot
            ? L.T("已彻底移除 DualSense 滤镜并注销 hidusbf 服务，驱动文件将在下次重启后自动清理。", "Removed DualSense filter and hidusbf service. Driver file will be cleaned up on next reboot.")
            : L.T("已彻底移除 DualSense 滤镜并卸载 hidusbf 超频驱动。", "Removed DualSense filter and uninstalled hidusbf overclock driver.");
    }

    // ---- Internal Driver Setup & Win32 Helpers ----

    static void EnsureNoPatchDriverInstalledAndVerified()
    {
        bool needCopy = true;
        if (File.Exists(SystemDriverPath))
        {
            try
            {
                if (string.Equals(Sha256Of(SystemDriverPath), NoPatchSha256, StringComparison.OrdinalIgnoreCase))
                    needCopy = false;
            }
            catch { }
        }

        if (needCopy)
        {
            if (!File.Exists(BundledDriverPath))
                throw new FileNotFoundException(L.T("缺少内置 HVCI 兼容驱动 drivers\\hidusbf.sys，请重新安装 DualFusion。", "Bundled HVCI-compatible driver drivers\\hidusbf.sys is missing. Please reinstall DualFusion."));

            string bundledHash = Sha256Of(BundledDriverPath);
            if (!string.Equals(bundledHash, NoPatchSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T("内置 hidusbf.sys 校验和异常，已中止安装。", "Bundled hidusbf.sys checksum mismatch; installation aborted."));

            File.Copy(BundledDriverPath, SystemDriverPath, overwrite: true);
        }

        nint scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm == 0)
            throw new IOException(L.F("无法打开服务管理器（错误码 {0}）。", "Failed to open Service Control Manager (code {0}).", Marshal.GetLastWin32Error()));

        try
        {
            nint svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
            if (svc == 0)
            {
                svc = CreateServiceW(
                    scm, ServiceName, "USB Mouse Rate Adjuster Lower Filter by SweetLow",
                    ServiceAllAccess, ServiceKernelDriver, ServiceDemandStart, ServiceErrorNormal,
                    @"\SystemRoot\system32\DRIVERS\hidusbf.sys",
                    null, 0, null, null, null);
                if (svc == 0)
                    throw new IOException(L.F("无法创建 hidusbf 驱动服务（错误码 {0}）。", "Failed to create hidusbf driver service (code {0}).", Marshal.GetLastWin32Error()));
            }

            try
            {
                // Pre-flight load test BEFORE attaching LowerFilters to any USB device!
                if (!StartServiceW(svc, 0, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1056) // 1056 = ERROR_SERVICE_ALREADY_RUNNING (expected & healthy!)
                    {
                        string reason = err switch
                        {
                            193 => L.T("系统拦截了不兼容的驱动格式（错误 193），请确认已替换为 NoPatch 版。", "Windows rejected an incompatible driver binary (error 193). Ensure NoPatch build is used."),
                            577 => L.T("Windows 未信任此驱动签名（错误 577）。", "Windows rejected the driver signature (error 577)."),
                            1275 => L.T("驱动被系统安全策略或反作弊拦截（错误 1275）。", "Driver blocked by security policy or anti-cheat (error 1275)."),
                            _ => L.F("测试加载 hidusbf 驱动失败（错误码 {0}）。", "Test-loading hidusbf driver failed (code {0}).", err)
                        };
                        throw new IOException(reason + L.T(" 未修改手柄注册表，手柄保持默认 250 Hz。", " Controller registry untouched; staying at 250 Hz."));
                    }
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    static (bool Installed, bool Running) QueryDriverService()
    {
        nint scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0) return (false, false);
        try
        {
            nint svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (svc == 0) return (false, false);
            try
            {
                return QueryServiceStatus(svc, out var st) ? (true, st.State == 4) : (true, false);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    static void RestoreDeviceEntry(nint set, ref SpDevInfoData dev, string[] oldFilters, int oldInterval)
    {
        SetMultiSzProperty(set, ref dev, SpdrpLowerFilters, oldFilters);
        if (oldInterval > 0) WriteDriverDword(set, ref dev, "bInterval", (uint)oldInterval);
        else DeleteDriverValue(set, ref dev, "bInterval");
    }

    static bool RestartDevice(nint set, ref SpDevInfoData dev)
    {
        // Prefer DICS_PROPCHANGE (DICS_FLAG_GLOBAL): atomic PnP stack stop/rebuild/start for LowerFilters changes.
        bool propOk = ChangeDeviceState(set, ref dev, DicsPropChange, DicsFlagGlobal);
        Thread.Sleep(300);
        uint cmRes = CM_Get_DevNode_Status(out uint status, out _, dev.DevInst, 0);
        if (!DeviceNeedsReplug(status, cmRes, propOk))
            return true;

        // Fallback: explicit disable + enable cycle (always re-enable in finally so the controller is never stranded).
        bool disabled = ChangeDeviceState(set, ref dev, DicsDisable, DicsFlagConfigSpecific);
        bool enabled = false;
        try
        {
            Thread.Sleep(450);
        }
        finally
        {
            enabled = ChangeDeviceState(set, ref dev, DicsEnable, DicsFlagConfigSpecific);
        }
        Thread.Sleep(350);
        uint cmRes2 = CM_Get_DevNode_Status(out uint status2, out _, dev.DevInst, 0);
        return !DeviceNeedsReplug(status2, cmRes2, disabled && enabled);
    }

    static bool ChangeDeviceState(nint set, ref SpDevInfoData dev, uint stateChange, uint scope)
    {
        var p = new SpPropChangeParams
        {
            ClassInstallHeader = new SpClassInstallHeader
            {
                CbSize = (uint)Marshal.SizeOf<SpClassInstallHeader>(),
                InstallFunction = DifPropertyChange
            },
            StateChange = stateChange,
            Scope = scope,
            HwProfile = 0
        };
        return SetupDiSetClassInstallParamsW(set, ref dev, ref p, (uint)Marshal.SizeOf<SpPropChangeParams>())
            && SetupDiCallClassInstaller(DifPropertyChange, set, ref dev);
    }

    static string GetInstanceId(nint set, ref SpDevInfoData dev)
    {
        SetupDiGetDeviceInstanceIdW(set, ref dev, null, 0, out uint needed);
        if (needed == 0) return "";
        var buf = new char[needed];
        return SetupDiGetDeviceInstanceIdW(set, ref dev, buf, needed, out _)
            ? new string(buf).TrimEnd('\0')
            : "";
    }

    static string GetStringProperty(nint set, ref SpDevInfoData dev, uint prop)
    {
        SetupDiGetDeviceRegistryPropertyW(set, ref dev, prop, out _, null, 0, out uint needed);
        if (needed < 2) return "";
        var buf = new byte[needed];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref dev, prop, out _, buf, needed, out _)) return "";
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    static string[] GetMultiSzProperty(nint set, ref SpDevInfoData dev, uint prop)
    {
        SetupDiGetDeviceRegistryPropertyW(set, ref dev, prop, out _, null, 0, out uint needed);
        if (needed < 2) return [];
        var buf = new byte[needed];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref dev, prop, out _, buf, needed, out _)) return [];
        return ParseMultiSz(buf);
    }

    static bool SetMultiSzProperty(nint set, ref SpDevInfoData dev, uint prop, string[] values)
    {
        byte[]? bytes = EncodeMultiSz(values);
        return SetupDiSetDeviceRegistryPropertyW(set, ref dev, prop, bytes, (uint)(bytes?.Length ?? 0));
    }

    static int ReadDriverDword(nint set, ref SpDevInfoData dev, string name)
    {
        nint key = SetupDiOpenDevRegKey(set, ref dev, DicsFlagGlobal, 0, DiregDrv, KeyRead);
        if (key == InvalidHandle || key == 0) return 0;
        try
        {
            uint size = 4;
            return RegQueryValueExW(key, name, 0, out uint type, out uint val, ref size) == 0 && type == RegDword
                ? (int)val
                : 0;
        }
        finally { RegCloseKey(key); }
    }

    static bool WriteDriverDword(nint set, ref SpDevInfoData dev, string name, uint value)
    {
        nint key = SetupDiOpenDevRegKey(set, ref dev, DicsFlagGlobal, 0, DiregDrv, KeyReadWrite);
        if (key == InvalidHandle || key == 0) return false;
        try
        {
            return RegSetValueExW(key, name, 0, RegDword, ref value, 4) == 0;
        }
        finally { RegCloseKey(key); }
    }

    static void DeleteDriverValue(nint set, ref SpDevInfoData dev, string name)
    {
        nint key = SetupDiOpenDevRegKey(set, ref dev, DicsFlagGlobal, 0, DiregDrv, KeyReadWrite);
        if (key == InvalidHandle || key == 0) return;
        try { RegDeleteValueW(key, name); }
        finally { RegCloseKey(key); }
    }
}
