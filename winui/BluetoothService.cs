using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace DualFusion;

internal static class BluetoothService
{
    const uint CmGetIdListFilterEnumerator = 0x00000001;
    const string BtClassicProtocolGuid = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";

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

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern nint BluetoothFindFirstRadio(ref BluetoothFindRadioParams pbtfrp, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindNextRadio(nint hFind, out nint phRadio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BluetoothFindRadioClose(nint hFind);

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

    internal static int NativeDeviceInfoStructSize => Marshal.SizeOf<BluetoothDeviceInfo>();
    internal static int NativeSearchParamsStructSize => Marshal.SizeOf<BluetoothDeviceSearchParams>();

    internal static void OpenWindowsBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write("打开蓝牙设置失败：" + ex.Message);
        }
    }

    internal static async Task<BluetoothEnvSnapshot> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            var (radioStatus, canToggle) = await ProbeRadioAsync(ct).ConfigureAwait(false);
            if (radioStatus == BluetoothRadioStatus.NoAdapter)
            {
                return new BluetoothEnvSnapshot(
                    BluetoothRadioStatus.NoAdapter,
                    CanToggleRadio: false,
                    HasPairedDualSense: false,
                    PairedDualSenseConnected: false);
            }

            // Even if Bluetooth radio is off, check whether a DualSense is remembered in paired records
            // (usually relevant once radio is on, but safe to probe quickly).
            PairedDualSenseInfo? paired = radioStatus == BluetoothRadioStatus.RadioOn
                ? await FindPairedDualSenseAsync(ct).ConfigureAwait(false)
                : null;

            return new BluetoothEnvSnapshot(
                RadioStatus: radioStatus,
                CanToggleRadio: canToggle,
                HasPairedDualSense: paired.HasValue,
                PairedDualSenseConnected: paired?.IsConnected == true,
                PairedDeviceName: paired?.Name ?? "",
                PairedIsEdge: paired?.IsEdge == true,
                ProbeFailed: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Write("蓝牙状态检测异常：" + ex.Message);
            return new BluetoothEnvSnapshot(
                BluetoothRadioStatus.Unknown,
                CanToggleRadio: false,
                HasPairedDualSense: false,
                PairedDualSenseConnected: false,
                ProbeFailed: true);
        }
    }

    static async Task<(BluetoothRadioStatus Status, bool CanToggle)> ProbeRadioAsync(CancellationToken ct)
    {
        bool winrtSawAdapter = false;
        BluetoothRadioStatus winrtStatus = BluetoothRadioStatus.Unknown;
        bool canToggle = false;

        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask(ct).ConfigureAwait(false);
            Radio? btRadio = null;
            foreach (var r in radios)
            {
                if (r.Kind != RadioKind.Bluetooth) continue;
                btRadio = r;
                if (r.State == RadioState.On) break;
            }
            if (btRadio != null)
            {
                winrtSawAdapter = true;
                winrtStatus = btRadio.State switch
                {
                    RadioState.On => BluetoothRadioStatus.RadioOn,
                    RadioState.Off => BluetoothRadioStatus.RadioOff,
                    RadioState.Disabled => BluetoothRadioStatus.RadioOff,
                    _ => BluetoothRadioStatus.Unknown
                };
                canToggle = btRadio.State == RadioState.Off;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (winrtSawAdapter && winrtStatus != BluetoothRadioStatus.Unknown)
            return (winrtStatus, canToggle);

        // Fallback / verification via WinRT BluetoothAdapter + Win32 BluetoothFindFirstRadio
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
            if (adapter != null)
            {
                try
                {
                    var radio = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false);
                    if (radio != null)
                    {
                        return radio.State switch
                        {
                            RadioState.On => (BluetoothRadioStatus.RadioOn, false),
                            RadioState.Off => (BluetoothRadioStatus.RadioOff, true),
                            RadioState.Disabled => (BluetoothRadioStatus.RadioOff, false),
                            _ => (HasWin32BluetoothRadio() ? BluetoothRadioStatus.RadioOn : BluetoothRadioStatus.RadioOff, false)
                        };
                    }
                }
                catch { }
                return (HasWin32BluetoothRadio() ? BluetoothRadioStatus.RadioOn : BluetoothRadioStatus.RadioOff, false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (HasWin32BluetoothRadio())
            return (BluetoothRadioStatus.RadioOn, false);

        return winrtSawAdapter
            ? (BluetoothRadioStatus.RadioOff, canToggle)
            : (BluetoothRadioStatus.NoAdapter, false);
    }

    static bool HasWin32BluetoothRadio()
    {
        try
        {
            var p = new BluetoothFindRadioParams { dwSize = (uint)Marshal.SizeOf<BluetoothFindRadioParams>() };
            nint hFind = BluetoothFindFirstRadio(ref p, out nint hRadio);
            if (hFind == 0) return false;
            try
            {
                if (hRadio != 0) CloseHandle(hRadio);
                return true;
            }
            finally
            {
                BluetoothFindRadioClose(hFind);
            }
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<(bool Ok, string Message)> TryTurnOnRadioAsync(CancellationToken ct = default)
    {
        try
        {
            var access = await Radio.RequestAccessAsync().AsTask(ct).ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed)
                return (false, L.T("系统限制应用切换蓝牙，已为您打开 Windows 蓝牙设置。", "Windows restricted radio access; opening Bluetooth Settings."));

            var radios = await Radio.GetRadiosAsync().AsTask(ct).ConfigureAwait(false);
            var btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (btRadio == null)
                return (false, L.T("未找到可开启的蓝牙适配器。", "No controllable Bluetooth adapter found."));

            if (btRadio.State == RadioState.On)
                return (true, "");

            var result = await btRadio.SetStateAsync(RadioState.On).AsTask(ct).ConfigureAwait(false);
            if (result == RadioAccessStatus.Allowed)
                return (true, "");

            return (false, L.T("无法直接开启蓝牙，请在 Windows 蓝牙设置中手动打开。", "Could not enable Bluetooth directly; please turn it on in Windows Settings."));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Write("开启蓝牙失败：" + ex.Message);
            return (false, L.T("无法直接开启蓝牙，请在 Windows 蓝牙设置中手动打开。", "Could not enable Bluetooth directly; please turn it on in Windows Settings."));
        }
    }

    static async Task<PairedDualSenseInfo?> FindPairedDualSenseAsync(CancellationToken ct)
    {
        var btEnumIds = EnumerateBthEnumDeviceIds();

        // 1) Fast Win32 BluetoothFindFirstDevice paired/remembered enumeration + BTHENUM VID/PID cross-check
        var win32Match = FindPairedViaWin32(btEnumIds);
        if (win32Match.HasValue) return win32Match;

        // 2) WinRT paired BluetoothDevice selector check (covers AEP metadata & DeviceInstanceId)
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            string[] extraProps =
            [
                "System.Devices.Aep.IsConnected",
                "System.Devices.DeviceInstanceId",
                "System.Devices.Aep.DeviceAddress"
            ];
            var devices = await DeviceInformation.FindAllAsync(selector, extraProps).AsTask(ct).ConfigureAwait(false);
            PairedDualSenseInfo? fallback = null;
            foreach (var dev in devices)
            {
                string instId = dev.Properties.TryGetValue("System.Devices.DeviceInstanceId", out var rawInst) && rawInst is string s ? s : dev.Id;
                string mac = dev.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var rawMac) && rawMac is string m
                    ? m.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToUpperInvariant()
                    : "";
                string combinedId = instId;
                if (mac.Length == 12)
                {
                    string? bthId = btEnumIds.FirstOrDefault(id => id.Contains(mac, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(bthId)) combinedId = combinedId + "|" + bthId;
                }

                if (!BluetoothMatcher.TryMatchDualSense(dev.Name, combinedId, out bool isEdge))
                    continue;

                bool connected = dev.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var rawConn) && rawConn is bool b && b;
                var info = new PairedDualSenseInfo(
                    string.IsNullOrWhiteSpace(dev.Name) ? BluetoothMatcher.FriendlyModelName(null, isEdge) : dev.Name,
                    combinedId,
                    isEdge,
                    connected);
                if (connected) return info;
                fallback ??= info;
            }
            return fallback;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    static PairedDualSenseInfo? FindPairedViaWin32(string[] btEnumIds)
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
            if (hFind == 0) return null;

            PairedDualSenseInfo? fallback = null;
            try
            {
                do
                {
                    if (!info.fRemembered && !info.fAuthenticated && !info.fConnected)
                        continue;

                    string mac = BluetoothMatcher.FormatMacHex(info.Address);
                    string? matchedBthId = btEnumIds.FirstOrDefault(id => id.Contains(mac, StringComparison.OrdinalIgnoreCase));
                    if (BluetoothMatcher.TryMatchDualSense(info.szName, matchedBthId, out bool isEdge))
                    {
                        var found = new PairedDualSenseInfo(
                            string.IsNullOrWhiteSpace(info.szName) ? BluetoothMatcher.FriendlyModelName(null, isEdge) : info.szName,
                            matchedBthId ?? mac,
                            isEdge,
                            info.fConnected);
                        if (found.IsConnected) return found;
                        fallback ??= found;
                    }
                    info.dwSize = (uint)Marshal.SizeOf<BluetoothDeviceInfo>();
                }
                while (BluetoothFindNextDevice(hFind, ref info));
            }
            finally
            {
                BluetoothFindDeviceClose(hFind);
            }
            return fallback;
        }
        catch
        {
            return null;
        }
    }

    static string[] EnumerateBthEnumDeviceIds()
    {
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, "BTHENUM", CmGetIdListFilterEnumerator) != 0 || len <= 1)
                return [];
            var buf = new char[len];
            if (CM_Get_Device_ID_ListW("BTHENUM", buf, len, CmGetIdListFilterEnumerator) != 0)
                return [];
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
        catch
        {
            return [];
        }
    }

    // Active Bluetooth Classic AEP scan for an unpaired DualSense / DualSense Edge in pairing mode,
    // followed by one-click custom SSP / JustWorks pairing.
    internal static async Task<(bool Paired, string Message)> ScanAndPairDualSenseAsync(
        Action<BluetoothScanState, string> reportProgress,
        CancellationToken ct,
        int timeoutMs = 14_000)
    {
        reportProgress(BluetoothScanState.Scanning, L.T("正在扫描配对中的 DualSense，请保持快速双闪蓝灯…", "Scanning for DualSense… keep lightbar double-blinking blue."));

        string aqs = $"System.Devices.Aep.ProtocolId:=\"{BtClassicProtocolGuid}\" AND System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#False";
        string[] props =
        [
            "System.Devices.Aep.IsPaired",
            "System.Devices.Aep.CanPair",
            "System.Devices.Aep.DeviceAddress",
            "System.Devices.DeviceInstanceId"
        ];

        DeviceWatcher? watcher = null;
        var foundTcs = new TaskCompletionSource<DeviceInformation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveredNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        object gate = new();

        void TryAccept(string id, string? name, DeviceInformation? info)
        {
            if (foundTcs.Task.IsCompleted) return;
            lock (gate)
            {
                if (!string.IsNullOrWhiteSpace(name)) discoveredNames[id] = name;
                else if (discoveredNames.TryGetValue(id, out var cached)) name = cached;
            }
            if (!BluetoothMatcher.TryMatchDualSense(name, id, out _)) return;
            if (info != null)
            {
                if (info.Pairing?.IsPaired == true) return;
                foundTcs.TrySetResult(info);
            }
        }

        try
        {
            watcher = DeviceInformation.CreateWatcher(aqs, props, DeviceInformationKind.AssociationEndpoint);
            watcher.Added += (sender, info) => TryAccept(info.Id, info.Name, info);
            watcher.Updated += async (sender, update) =>
            {
                if (foundTcs.Task.IsCompleted) return;
                string? name = update.Properties.TryGetValue("System.ItemNameDisplay", out var rawName) && rawName is string s ? s : null;
                lock (gate)
                {
                    if (!string.IsNullOrWhiteSpace(name)) discoveredNames[update.Id] = name;
                    else if (discoveredNames.TryGetValue(update.Id, out var cached)) name = cached;
                }
                if (!BluetoothMatcher.TryMatchDualSense(name, update.Id, out bool _)) return;
                try
                {
                    var full = await DeviceInformation.CreateFromIdAsync(update.Id, props, DeviceInformationKind.AssociationEndpoint).AsTask(ct).ConfigureAwait(false);
                    TryAccept(full.Id, full.Name, full);
                }
                catch { }
            };
            watcher.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            DeviceInformation target;
            try
            {
                target = await foundTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                string notFoundMsg = L.T(
                    "未发现配对中的手柄：请确认灯条快速双闪蓝灯，或点右侧「蓝牙设置」手动配对",
                    "No pairing DualSense found — verify fast double-blink or use BT Settings");
                reportProgress(BluetoothScanState.NotFound, notFoundMsg);
                return (false, notFoundMsg);
            }
            finally
            {
                SafeStopWatcher(watcher);
                watcher = null;
            }

            string displayName = string.IsNullOrWhiteSpace(target.Name) ? "DualSense Wireless Controller" : target.Name;
            reportProgress(BluetoothScanState.Pairing, L.F("已发现 {0}，正在一键配对…", "Found {0} — pairing now…", displayName));

            if (target.Pairing == null || !target.Pairing.CanPair)
            {
                string failMsg = L.T("当前设备暂不支持应用内配对，请点右侧「蓝牙设置」完成配对", "In-app pairing unavailable for this device — open BT Settings to pair");
                reportProgress(BluetoothScanState.Failed, failMsg);
                return (false, failMsg);
            }

            var custom = target.Pairing.Custom;
            void OnPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
            {
                switch (args.PairingKind)
                {
                    case DevicePairingKinds.ProvidePin:
                        args.Accept("0000");
                        break;
                    default:
                        args.Accept();
                        break;
                }
            }

            custom.PairingRequested += OnPairingRequested;
            try
            {
                var kinds = DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmPinMatch;
                var pairResult = await custom.PairAsync(kinds, DevicePairingProtectionLevel.Default).AsTask(ct).ConfigureAwait(false);
                if (pairResult.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                {
                    string okMsg = L.F("已配对 {0}！等待手柄自动建立连接…", "Paired {0}! Waiting for controller connection…", displayName);
                    reportProgress(BluetoothScanState.PairedWaitingConnect, okMsg);
                    return (true, okMsg);
                }

                string errMsg = L.F(
                    "配对未完成（{0}），请点右侧「蓝牙设置」手动选择 {1}",
                    "Pairing did not finish ({0}) — open BT Settings and pick {1}",
                    pairResult.Status.ToString(),
                    displayName);
                reportProgress(BluetoothScanState.Failed, errMsg);
                return (false, errMsg);
            }
            finally
            {
                custom.PairingRequested -= OnPairingRequested;
            }
        }
        catch (OperationCanceledException)
        {
            reportProgress(BluetoothScanState.Idle, "");
            return (false, "");
        }
        catch (Exception ex)
        {
            Log.Write("应用内蓝牙扫描配对异常：" + ex.Message);
            string errMsg = L.T(
                "应用内扫描配对不可用，请点右侧「蓝牙设置」手动配对 DualSense",
                "In-app pairing unavailable — open BT Settings to pair DualSense");
            reportProgress(BluetoothScanState.Failed, errMsg);
            return (false, errMsg);
        }
        finally
        {
            SafeStopWatcher(watcher);
        }
    }

    static void SafeStopWatcher(DeviceWatcher? watcher)
    {
        if (watcher == null) return;
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        catch { }
    }
}
