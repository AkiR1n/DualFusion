using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel;

namespace DualFusion;

/// <summary>
/// Runtime & compile-time Microsoft Store / MSIX environment helper.
/// Keeps GitHub NSIS builds 100% unchanged while ensuring MSIX Store builds
/// satisfy Policy 10.2.2 (no external binary self-updater) and Policy 10.2.4
/// (no embedded .sys / local root cert installers; guide users to official signed drivers).
/// </summary>
internal static class StoreEnv
{
    internal const string StartupTaskId = "DualFusionStartup";

    // Official Microsoft-signed / WHQL external driver sources
    internal const string ViGEmBusUrl = "https://github.com/nefarius/ViGEmBus/releases/latest";
    internal const string HidHideUrl = "https://github.com/nefarius/HidHide/releases/latest";
    internal const string UsbipDriverUrl = "https://github.com/vadimgrn/usbip-win2/releases/latest";
    internal const string HidUsbfUrl = "https://github.com/LordOfMice/hidusbf";
    internal const string PrivacyPolicyUrl = "https://github.com/AkiR1n/DualFusion/blob/main/PRIVACY.md";
    internal const string GuideUrl = "https://github.com/AkiR1n/DualFusion/blob/main/docs/GUIDE.zh-CN.md";
    internal const string GitHubReleasesUrl = "https://github.com/AkiR1n/DualFusion/releases/latest";
    internal const string StoreProductId = "9N495BC83M6W";
    internal const string StoreUpdatesUri = "ms-windows-store://pdp/?ProductId=9N495BC83M6W";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);

    static readonly Lazy<bool> PackagedLazy = new(() =>
    {
        try
        {
            int len = 0;
            int rc = GetCurrentPackageFullName(ref len, null);
            // ERROR_INSUFFICIENT_BUFFER (122) means we have a valid MSIX package identity
            return rc == 122 && len > 0;
        }
        catch
        {
            return false;
        }
    });

    /// <summary>True when running inside an MSIX package identity (WindowsApps).</summary>
    internal static bool IsPackaged => PackagedLazy.Value;

    /// <summary>True for Microsoft Store MSIX builds (compile-time or packaged runtime).</summary>
    internal static bool IsStoreBuild =>
#if DUALFUSION_STORE
        true;
#else
        IsPackaged;
#endif

    internal static void OpenUrl(string url)
    {
        if (App.Testing) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("打开链接失败：" + ex.Message); }
    }

    internal static async Task<bool> IsStartupTaskEnabledAsync()
    {
        if (!IsPackaged) return false;
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        catch (Exception ex)
        {
            Log.Write("StartupTask 查询：" + ex.Message);
            return false;
        }
    }

    internal static async Task<bool> SetStartupTaskAsync(bool enable)
    {
        if (!IsPackaged) return false;
        var task = await StartupTask.GetAsync(StartupTaskId);
        if (!enable)
        {
            task.Disable();
            return false;
        }

        var state = await task.RequestEnableAsync();
        return state switch
        {
            StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => true,
            StartupTaskState.DisabledByUser => throw new InvalidOperationException(
                L.T("开机自启动已在 Windows 设置中被手动禁用，请前往「Windows 设置 → 应用 → 启动」重新开启 DualFusion。",
                    "Startup is disabled in Windows Settings. Re-enable DualFusion under Settings → Apps → Startup.")),
            StartupTaskState.DisabledByPolicy => throw new InvalidOperationException(
                L.T("开机自启动已被系统策略禁用。", "Startup is disabled by system policy.")),
            _ => false
        };
    }
}
