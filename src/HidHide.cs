using System;
using System.IO;
using System.Text;
using System.Linq;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// HidHide's control handle serializes each list read / update with the configuration client.
// https://docs.nefarius.at/projects/HidHide/API-Documentation/
sealed class HideDriver : IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint attr,uint mode,uint flags,nint template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,uint code,byte[]? input,int length,[Out] byte[]? output,int capacity,out int written,nint async);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool QueryFullProcessImageNameW(nint process,uint flags,StringBuilder name,ref int count);
    readonly SafeFileHandle handle;
    public HideDriver(){
        handle=CreateFileW(@"\\.\HidHide",0x80000000,7,0,3,128,0);
        if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Dispose()=>handle.Dispose();
    public static string Image(){
        using var process=Process.GetCurrentProcess();
        int count=32768;
        var name=new StringBuilder(count);
        if(!QueryFullProcessImageNameW(process.Handle,1,name,ref count))throw new Win32Exception();
        return name.ToString();
    }
    int Io(uint offset,byte[]? input,byte[]? output){
        if(!DeviceIoControl(handle,0x80016000u+offset*4,input,input?.Length??0,output,output?.Length??0,out int n,0))
            throw new Win32Exception();
        return n;
    }
    string[] List(uint offset){
        var size=Io(offset,null,null);
        if(size<0 || size>4_000_000 || size%2!=0)throw new InvalidDataException(L.T("HidHide 列表大小异常","Invalid HidHide list size"));
        if(size==0)return [];
        var data=new byte[size];
        int actual=Io(offset,null,data);
        return Encoding.Unicode.GetString(data,0,actual).Split('\0',StringSplitOptions.RemoveEmptyEntries);
    }
    static byte[] Pack(string[] list)=>Encoding.Unicode.GetBytes(string.Join('\0',list)+"\0\0");
    bool Flag(uint offset){
        var one=new byte[1];
        if(Io(offset,null,one)!=1)throw new InvalidDataException(L.T("无法读取 HidHide 状态","Cannot read HidHide state"));
        return one[0]!=0;
    }
    public string[] Apps {get=>List(0);set=>Io(1,Pack(value),null);}
    public string[] Devices {get=>List(2);set=>Io(3,Pack(value),null);}
    public bool Active {get=>Flag(4);set=>Io(5,[value?(byte)1:(byte)0],null);}
    public bool Inverse=>Flag(6);
}

sealed record HideChange(string Device,string Image,bool AddApp,bool Activate,int Owner)
{
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    public static HideChange Plan(string id,string image,string[] apps,string[] devices,bool active,bool inverse){
        if(inverse)throw new IOException(L.T("HidHide 正在使用反向名单，请先检查设置。","HidHide is in inverse-cloak mode; check HidHide settings."));
        if(!active && devices.Length>0)throw new IOException(L.T("HidHide 有停用的设备规则，请先手动检查。","HidHide has inactive device rules; check HidHide Client."));
        if(devices.Any(x=>Names.Equals(id,x.Split('!')[0])))throw new IOException(L.T("此手柄已有 HidHide 规则，请先手动检查。","This controller already has a HidHide rule; check HidHide Client."));
        return new(id,image,!apps.Contains(image,Names),!active,Environment.ProcessId);
    }
    public string[] Remove(string[] list,string entry)=>list.Where(x=>!Names.Equals(x,entry)).ToArray();
    public bool Ready(HideDriver h)=>h.Active && !h.Inverse && h.Devices.Contains(Device,Names) && h.Apps.Contains(Image,Names);
    public void Restore(HideDriver h){
        var devices=h.Devices;
        var remaining=Remove(devices,Device);
        if(remaining.Length!=devices.Length)h.Devices=remaining;
        if(Activate && remaining.Length==0 && h.Active)h.Active=false;
        if(AddApp && !h.Inverse){
            var apps=h.Apps;
            var keep=Remove(apps,Image);
            if(keep.Length!=apps.Length)h.Apps=keep;
        }
    }
}

enum HidHideState
{
    Unknown = 0,
    NotInstalled = 1,
    Stopped = 2,
    InverseMode = 3,
    Busy = 4,
    AccessDenied = 5,
    Ready = 6
}

readonly record struct HidHideProbe(HidHideState State, bool Installed, bool Usable, int ErrorCode = 0);

sealed class Takeover : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct ScmServiceStatus { public uint Type, State, Controls, Exit, Specific, Check, Wait; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatus(nint service, out ScmServiceStatus status);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(nint handle);

    internal static HidHideProbe ClassifyProbe(bool? scmInstalled, bool? scmRunning, int scmError, bool handleOpened, bool inverse, int handleError)
    {
        if (handleOpened)
            return inverse
                ? new HidHideProbe(HidHideState.InverseMode, Installed: true, Usable: false)
                : new HidHideProbe(HidHideState.Ready, Installed: true, Usable: true);

        if (scmInstalled == false && scmError == 1060)
            return new HidHideProbe(HidHideState.NotInstalled, Installed: false, Usable: false, ErrorCode: 1060);

        if (scmInstalled == true && scmRunning == false)
            return new HidHideProbe(HidHideState.Stopped, Installed: true, Usable: false, ErrorCode: handleError);

        if (handleError == 32)
            return new HidHideProbe(HidHideState.Busy, Installed: true, Usable: false, ErrorCode: 32);

        if (handleError == 5)
            return new HidHideProbe(HidHideState.AccessDenied, Installed: scmInstalled != false, Usable: false, ErrorCode: 5);

        if (handleError == 2)
        {
            if (scmInstalled == true)
                return new HidHideProbe(HidHideState.Stopped, Installed: true, Usable: false, ErrorCode: 2);
            if (scmInstalled == false)
                return new HidHideProbe(HidHideState.NotInstalled, Installed: false, Usable: false, ErrorCode: 2);
        }

        return new HidHideProbe(HidHideState.Unknown, Installed: scmInstalled == true, Usable: false, ErrorCode: handleError != 0 ? handleError : scmError);
    }

    public static HidHideProbe Inspect()
    {
        bool? scmInstalled = null;
        bool? scmRunning = null;
        int scmError = 0;
        try
        {
            nint mgr = OpenSCManager(null, null, 1);
            if (mgr != 0)
            {
                try
                {
                    nint svc = OpenService(mgr, "HidHide", 4);
                    if (svc != 0)
                    {
                        scmInstalled = true;
                        try
                        {
                            if (QueryServiceStatus(svc, out var st))
                                scmRunning = st.State == 4;
                        }
                        finally { CloseServiceHandle(svc); }
                    }
                    else
                    {
                        scmError = Marshal.GetLastWin32Error();
                        if (scmError == 1060) scmInstalled = false;
                    }
                }
                finally { CloseServiceHandle(mgr); }
            }
            else
            {
                scmError = Marshal.GetLastWin32Error();
            }
        }
        catch { }

        if (scmInstalled == false && scmError == 1060)
            return new HidHideProbe(HidHideState.NotInstalled, Installed: false, Usable: false, ErrorCode: 1060);

        if (scmInstalled == true && scmRunning == false)
            return new HidHideProbe(HidHideState.Stopped, Installed: true, Usable: false);

        try
        {
            using var h = new HideDriver();
            return ClassifyProbe(scmInstalled, scmRunning, scmError, handleOpened: true, inverse: h.Inverse, handleError: 0);
        }
        catch (Win32Exception ex)
        {
            return ClassifyProbe(scmInstalled, scmRunning, scmError, handleOpened: false, inverse: false, handleError: ex.NativeErrorCode);
        }
        catch
        {
            return ClassifyProbe(scmInstalled, scmRunning, scmError, handleOpened: false, inverse: false, handleError: 0);
        }
    }

    public static string DescribeUnavailable(HidHideProbe probe) => probe.State switch
    {
        HidHideState.InverseMode => L.T(
            "检测到 HidHide 已安装，但当前处于「反向名单（Inverse）」模式。请打开 HidHide Client 取消勾选 Inverse application cloak 后再开启。",
            "HidHide is installed, but Inverse application cloak is enabled. Uncheck Inverse mode in HidHide Client and try again."),
        HidHideState.Busy => L.T(
            "检测到 HidHide 控制接口正被占用（通常是因为 HidHide 配置器窗口处于打开状态）。请关闭 HidHide Client 后重试。",
            "HidHide is currently busy (HidHide Client is likely open). Close HidHide Client and try again."),
        HidHideState.Stopped => L.T(
            "检测到 HidHide 已安装，但驱动服务当前未运行。请重新插拔手柄或重启电脑后重试。",
            "HidHide is installed, but its driver service is not running. Replug the controller or restart Windows and try again."),
        HidHideState.AccessDenied => L.T(
            "检测到 HidHide 已安装，但当前进程无权访问其控制接口。请检查权限或以管理员运行后重试。",
            "HidHide is installed, but access to its control interface was denied. Check permissions or run as administrator."),
        HidHideState.NotInstalled => L.T(
            "尚未安装 HidHide 驱动。请先在「软件设置 → 驱动」安装官方 HidHide，安装后重新插拔手柄。",
            "HidHide driver is not installed. Install official HidHide in Settings → Drivers and replug your controller."),
        _ => L.T(
            "暂时无法确认 HidHide 状态。请检查是否已安装官方 HidHide、关闭其配置器并确认未开启反向名单。",
            "Unable to verify HidHide status. Ensure official HidHide is installed, HidHide Client is closed, and Inverse mode is off.")
    };
    public static string Preference=>Path.Combine(Settings.Folder,"takeover.enabled");
    public static string DisabledPreference=>Path.Combine(Settings.Folder,"takeover.disabled");
    static string Journal=>Path.Combine(Settings.Folder,"hidhide-session.json");
    public static bool ResolvePreference(bool enabledFileExists,bool disabledFileExists,bool driverAvailable)=>
        disabledFileExists?false:enabledFileExists?true:driverAvailable;
    public static bool LoadPreference()=>
        ResolvePreference(File.Exists(Preference),File.Exists(DisabledPreference),Available());
    public static void SavePreference(bool enabled){
        Directory.CreateDirectory(Settings.Folder);
        if(enabled){
            File.WriteAllText(Preference,"1");
            if(File.Exists(DisabledPreference))File.Delete(DisabledPreference);
        }else{
            File.WriteAllText(DisabledPreference,"1");
            if(File.Exists(Preference))File.Delete(Preference);
        }
    }
    static string Signal(int pid)=>@"Local\DualFusion.FilterReady."+pid;
    Process? watcher;
    HideChange? lease;
    public bool Active=>lease!=null;
    public string ActiveDeviceId=>lease?.Device??"";
    public bool SteamAllowlisted {get;private set;}
    public static bool HasSteamAllowlisted(){
        try{
            using var h=new HideDriver();
            return !h.Inverse && h.Apps.Any(a=>a.EndsWith(@"\steam.exe",StringComparison.OrdinalIgnoreCase));
        }catch{return false;}
    }
    public static string DeviceId(string path){
        var parts=path.Split('#');
        if(parts.Length<4 || !parts[0].EndsWith(@"\hid",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException(L.T("无效的手柄路径","Invalid controller path"));
        return (@"HID\"+parts[1]+@"\"+parts[2]).ToUpperInvariant();
    }
    public static bool Available() => Inspect().Usable;
    // A separate instance opens a process handle before we change persistent rules.
    public static void Watch(int pid){
        using var parent=Process.GetProcessById(pid);
        _=parent.Handle;
        using(var ready=EventWaitHandle.OpenExisting(Signal(pid)))ready.Set();
        parent.WaitForExit();
        Recover(pid);
    }
    void Protect(){
        if(watcher is {HasExited:false})return;
        watcher?.Dispose();
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,Signal(Environment.ProcessId));
        watcher=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--filter-guard "+Environment.ProcessId){UseShellExecute=false});
        if(watcher==null || !ready.WaitOne(5000) || watcher.HasExited)throw new IOException(L.T("无法启动手柄恢复进程","Failed to start HidHide recovery guard"));
    }
    public static bool Recover(int owner=0){
        if(!File.Exists(Journal))return true;
        for(int attempt=0;attempt<15;attempt++){
            try{
                using var h=new HideDriver();
                if(!File.Exists(Journal))return true;
                var change=JsonSerializer.Deserialize(File.ReadAllText(Journal),CoreJsonContext.Default.HideChange)??throw new InvalidDataException();
                if(owner!=0 && change.Owner!=owner)return true;
                change.Restore(h);
                File.Delete(Journal);
                Log.Write("HidHide 已撤销本次接管规则");
                return true;
            }catch(System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 2 or 3){
                Log.Write("HidHide 驱动未就绪，跳过恢复重试："+e.Message);
                return false;
            }catch(Exception e){
                if(attempt==14)Log.Write("HidHide 恢复失败："+e.Message);
                else Thread.Sleep(90);
            }
        }
        return false;
    }
    public void Start(string path, bool cycleHandle = false){
        if(Active)return;
        string id=DeviceId(path);
        if(!Reports.IsPhysical(path) || !Reports.FilterAttached(id))throw new IOException(L.T("HidHide 未加载，请安装后重新插拔手柄。","HidHide filter is not attached. Install HidHide and replug the controller."));
        Protect();
        if(!Recover())throw new IOException(L.T("请先在 HidHide 中恢复手柄","Unhide the controller in HidHide first"));
        Directory.CreateDirectory(Settings.Folder);
        using(var h=new HideDriver()){
            var apps=h.Apps;
            var devices=h.Devices;
            SteamAllowlisted = !h.Inverse && apps.Any(a=>a.EndsWith(@"\steam.exe",StringComparison.OrdinalIgnoreCase));
            var plan=HideChange.Plan(id,HideDriver.Image(),apps,devices,h.Active,h.Inverse);
            string tmp=Journal+".new";
            using(var file=new FileStream(tmp,FileMode.Create,FileAccess.Write,FileShare.None)){
                JsonSerializer.Serialize(file,plan,CoreJsonContext.Default.HideChange);
                file.Flush(true);
            }
            File.Move(tmp,Journal);
            try{
                if(plan.AddApp)h.Apps=[..apps,plan.Image];
                h.Devices=[..devices,id];
                if(plan.Activate)h.Active=true;
                if(!plan.Ready(h))throw new IOException(L.T("HidHide 规则校验失败","HidHide rule verification failed"));
                lease=plan;
                Log.Write("HidHide 接管已验证 "+id+(SteamAllowlisted?"（警告：白名单含 Steam）":""));
            }catch{
                plan.Restore(h);
                File.Delete(Journal);
                throw;
            }
        }
        // Always release the exclusive \\.\HidHide control handle BEFORE cycling the HID devnode.
        if(cycleHandle && VirtualSense.Elevated)
            Reports.CycleHidDevice(id);
    }
    public bool Valid(){
        if(lease==null || watcher?.HasExited!=false)return false;
        using var h=new HideDriver();
        return lease.Ready(h);
    }
    public bool ValidFor(string devicePath){
        if(lease==null)return false;
        string expected;
        try{expected=DeviceId(devicePath);}catch{return false;}
        return lease.Device.Equals(expected,StringComparison.OrdinalIgnoreCase) && Valid();
    }
    public bool Release(bool cycleOnRelease = false){
        if(lease==null)return false;
        string devId=lease.Device;
        if(Recover(Environment.ProcessId)){
            lease=null;
            SteamAllowlisted=false;
            if(cycleOnRelease && VirtualSense.Elevated && !string.IsNullOrEmpty(devId))
                return Reports.CycleHidDevice(devId);
            return false;
        }
        else throw new IOException(L.T("恢复失败，请关闭 HidHide 配置器后重连","Restore failed; close HidHide Client and reconnect"));
    }
    public void Dispose(){
        try{Release();}finally{watcher?.Dispose();}
    }
}
