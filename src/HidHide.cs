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

sealed class Takeover : IDisposable
{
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
    public static bool Available(){
        try{using var h=new HideDriver();return !h.Inverse;}catch{return false;}
    }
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
                var change=JsonSerializer.Deserialize<HideChange>(File.ReadAllText(Journal))??throw new InvalidDataException();
                if(owner!=0 && change.Owner!=owner)return true;
                change.Restore(h);
                File.Delete(Journal);
                Log.Write("HidHide 已撤销本次接管规则");
                return true;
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
                JsonSerializer.Serialize(file,plan);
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
    public void Release(bool cycleOnRelease = false){
        if(lease==null)return;
        string devId=lease.Device;
        if(Recover(Environment.ProcessId)){
            lease=null;
            SteamAllowlisted=false;
            if(cycleOnRelease && VirtualSense.Elevated && !string.IsNullOrEmpty(devId))
                Reports.CycleHidDevice(devId);
        }
        else throw new IOException(L.T("恢复失败，请关闭 HidHide 配置器后重连","Restore failed; close HidHide Client and reconnect"));
    }
    public void Dispose(){
        try{Release();}finally{watcher?.Dispose();}
    }
}
