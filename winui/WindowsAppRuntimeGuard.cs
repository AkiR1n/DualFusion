using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace DualFusion;

/// <summary>
/// Manages explicit Windows App Runtime 1.8 initialization for unpackaged framework-dependent
/// (-p:FrameworkDependent=true) builds so CLI modes (--test, --filter-guard) and pure-Win32
/// HeadlessHost run without loading WinAppSDK, and missing runtime environments show a friendly
/// bilingual Win32 guidance prompt instead of silently terminating.
/// </summary>
internal static class WindowsAppRuntimeGuard
{
    internal const string DownloadPageUrl = "https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads";
    internal const string WingetInstallCommand = "winget install Microsoft.WindowsAppRuntime.1.8";
    internal const string DefaultRequiredChannel = "1.8";
    internal const string DefaultRequiredMinVersion =
#if DUALFUSION_FRAMEWORK_DEPENDENT
        global::Microsoft.WindowsAppSDK.Runtime.Version.DotQuadString;
#else
        "8000.994.2142.0";
#endif

#if DUALFUSION_FRAMEWORK_DEPENDENT
    const uint MbYesNo = 0x00000004;
    const uint MbIconWarning = 0x00000030;
    const uint MbSetForeground = 0x00010000;
    const int IdYes = 6;

    static int initialized;
#endif

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetModuleFileNameW(nint hModule, char[] lpFilename, uint nSize);

    internal static bool IsFrameworkDependentBuild =>
#if DUALFUSION_FRAMEWORK_DEPENDENT
        true;
#else
        false;
#endif

    internal static string RequiredChannel =>
#if DUALFUSION_FRAMEWORK_DEPENDENT
        string.Concat(
            global::Microsoft.WindowsAppSDK.Release.Major.ToString(CultureInfo.InvariantCulture),
            ".",
            global::Microsoft.WindowsAppSDK.Release.Minor.ToString(CultureInfo.InvariantCulture));
#else
        DefaultRequiredChannel;
#endif

    internal static string FormatMissingRuntimeTitle(bool isEnglish, string? channel = null)
    {
        string ch = string.IsNullOrWhiteSpace(channel) ? RequiredChannel : channel;
        return isEnglish
            ? $"DualFusion — Windows App Runtime {ch} Required"
            : $"DualFusion — 需要安装 Windows App Runtime {ch}";
    }

    internal static string FormatMissingRuntimeMessage(bool isEnglish, string? channel, string? minVersion, int hresult)
    {
        string ch = string.IsNullOrWhiteSpace(channel) ? RequiredChannel : channel;
        string ver = string.IsNullOrWhiteSpace(minVersion) ? DefaultRequiredMinVersion : minVersion;
        string hrHex = string.Format(CultureInfo.InvariantCulture, "0x{0:X8}", unchecked((uint)hresult));

        if (isEnglish)
        {
            return
                $"This DualFusion Slim (framework-dependent) build requires Microsoft Windows App Runtime {ch} (minimum {ver}) to display the WinUI 3 interface.\n\n" +
                $"Error code: {hrHex}\n\n" +
                $"How to install:\n" +
                $"• Click \"Yes\" to open the official Microsoft Windows App SDK {ch} download page.\n" +
                $"• Or run in Terminal: {WingetInstallCommand}\n" +
                $"• Alternatively, use the full self-contained DualFusion installer/portable build.";
        }

        return
            $"当前运行的是 DualFusion 框架依赖极轻版，需要系统已安装 Microsoft Windows App Runtime {ch}（最低版本 {ver}）才能启动 WinUI 3 界面。\n\n" +
            $"错误代码：{hrHex}\n\n" +
            $"安装方式：\n" +
            $"• 点击「是」直接打开微软官方 Windows App SDK {ch} 下载页；\n" +
            $"• 或在终端执行：{WingetInstallCommand}\n" +
            $"• 也可改用开箱即用的 DualFusion 完整自包含安装版 / 便携版。";
    }

    internal static string? NormalizeVersionToken(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        string trimmed = version.Trim();
        int cut = trimmed.IndexOfAny([' ', '\t', '(', '+']);
        string token = cut > 0 ? trimmed[..cut].Trim() : trimmed;
        return token.Length > 0 ? token : null;
    }

    internal static string FormatWinUiVersion(
        string? localFileVersion,
        string? loadedModuleVersion,
        string? assemblyVersion,
        bool isFrameworkDependent,
        bool isEnglish)
    {
        string? local = NormalizeVersionToken(localFileVersion);
        string? loaded = NormalizeVersionToken(loadedModuleVersion);
        string? asm = NormalizeVersionToken(assemblyVersion);

        if (isFrameworkDependent)
        {
            string tag = isEnglish ? "System" : "系统";
            string? resolved = loaded ?? local ?? asm;
            return resolved != null
                ? $"{resolved} ({tag})"
                : (isEnglish ? "System runtime" : "系统运行时");
        }

        return local ?? loaded ?? asm ?? (isEnglish ? "Missing" : "缺失");
    }

    internal static string? TryGetLoadedModuleFileVersion(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName)) return null;
        try
        {
            nint handle = GetModuleHandleW(moduleName);
            if (handle == 0) return null;
            char[] buffer = new char[1024];
            uint len = GetModuleFileNameW(handle, buffer, (uint)buffer.Length);
            if (len == 0 || len >= buffer.Length) return null;
            string path = new(buffer, 0, (int)len);
            if (!File.Exists(path)) return null;
            string? ver = FileVersionInfo.GetVersionInfo(path).FileVersion;
            return string.IsNullOrWhiteSpace(ver) ? null : ver.Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static string? TryReadLocalFileVersion(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            string? ver = FileVersionInfo.GetVersionInfo(path).FileVersion;
            return string.IsNullOrWhiteSpace(ver) ? null : ver.Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static bool EnsureInitialized(bool testing)
    {
#if !DUALFUSION_FRAMEWORK_DEPENDENT
        _ = testing;
        return true;
#else
        if (Volatile.Read(ref initialized) != 0) return true;
        if (StoreEnv.IsPackaged)
        {
            Volatile.Write(ref initialized, 1);
            return true;
        }

        if (TryInitializeBootstrap(
                global::Microsoft.WindowsAppSDK.Release.MajorMinor,
                global::Microsoft.WindowsAppSDK.Release.VersionTag,
                global::Microsoft.WindowsAppSDK.Runtime.Version.UInt64,
                out int hr))
        {
            Volatile.Write(ref initialized, 1);
            return true;
        }

        HandleMissingRuntime(testing, hr);
        return false;
#endif
    }

#if DUALFUSION_FRAMEWORK_DEPENDENT
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryInitializeBootstrap(uint majorMinorVersion, string versionTag, ulong minVersionUInt64, out int hresult)
    {
        try
        {
            var minVersion = new global::Microsoft.Windows.ApplicationModel.DynamicDependency.PackageVersion(minVersionUInt64);
            return global::Microsoft.Windows.ApplicationModel.DynamicDependency.Bootstrap.TryInitialize(
                majorMinorVersion,
                versionTag,
                minVersion,
                global::Microsoft.Windows.ApplicationModel.DynamicDependency.Bootstrap.InitializeOptions.None,
                out hresult);
        }
        catch (Exception ex)
        {
            hresult = ex.HResult != 0 ? ex.HResult : unchecked((int)0x8007007E);
            return false;
        }
    }

    static void HandleMissingRuntime(bool testing, int hresult)
    {
        bool isEnglish = L.IsEnglish;
        string title = FormatMissingRuntimeTitle(isEnglish, RequiredChannel);
        string message = FormatMissingRuntimeMessage(isEnglish, RequiredChannel, DefaultRequiredMinVersion, hresult);

        Log.Write($"Windows App Runtime {RequiredChannel} 初始化失败 (hr=0x{unchecked((uint)hresult):X8})：{message.Replace("\n", " ")}");
        Environment.ExitCode = hresult != 0 ? hresult : 1;

        if (testing)
        {
            try { File.WriteAllText(App.FileInApp("smoke-error.txt"), title + Environment.NewLine + message); } catch { }
            return;
        }

        int choice = Shell.MessageBox(0, message, title, MbYesNo | MbIconWarning | MbSetForeground);
        if (choice == IdYes)
        {
            try { Process.Start(new ProcessStartInfo(DownloadPageUrl) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write("打开 Windows App Runtime 下载页失败：" + ex.Message); }
        }
    }
#endif
}
