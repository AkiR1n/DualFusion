using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DualFusion;

internal readonly record struct ElevationSetupPlan(
    bool InstallUsbip = false,
    bool EnableBtDs5 = false,
    bool EnableOverclock = false,
    bool? SetHidHide = null,
    bool SetAlwaysAdmin = false,
    bool MarkOobeDone = false,
    bool ShowBtReadyHud = false,
    int ProfileIndex = -1,
    OutputMode? InitialMode = null,
    bool InitialModeBluetooth = false)
{
    internal bool HasAny => InstallUsbip || EnableBtDs5 || EnableOverclock || SetHidHide.HasValue
        || SetAlwaysAdmin || MarkOobeDone || ShowBtReadyHud || InitialMode.HasValue;

    internal static string ToFlags(ElevationSetupPlan p)
    {
        var sb = new System.Text.StringBuilder();
        if (p.InstallUsbip) sb.Append(" --setup-usbip");
        if (p.EnableBtDs5) sb.Append(" --setup-bt-ds5");
        if (p.EnableOverclock) sb.Append(" --setup-oc");
        if (p.SetHidHide == true) sb.Append(" --setup-hidhide-on");
        else if (p.SetHidHide == false) sb.Append(" --setup-hidhide-off");
        if (p.SetAlwaysAdmin) sb.Append(" --setup-always-admin");
        if (p.MarkOobeDone) sb.Append(" --oobe-done");
        if (p.ShowBtReadyHud) sb.Append(" --hud-bt-ready");
        if (p.ProfileIndex >= 0) sb.Append(" --setup-profile ").Append(p.ProfileIndex);
        if (p.InitialMode is OutputMode initial && Enum.IsDefined(initial))
        {
            sb.Append(" --setup-mode ").Append(initial);
            if (p.InitialModeBluetooth) sb.Append(" --setup-mode-bt");
        }
        return sb.ToString();
    }

    internal static ElevationSetupPlan Parse(string[] args)
    {
        bool? hid = args.Contains("--setup-hidhide-on") ? true
            : args.Contains("--setup-hidhide-off") ? false
            : null;
        int profIdx = -1;
        OutputMode? initialMode = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (profIdx < 0 && args[i] == "--setup-profile" && int.TryParse(args[i + 1], out int parsed) && parsed >= 0)
            {
                profIdx = parsed;
            }
            else if (initialMode == null && args[i] == "--setup-mode" &&
                     Enum.TryParse<OutputMode>(args[i + 1], ignoreCase: true, out var parsedMode) &&
                     Enum.IsDefined(parsedMode))
            {
                initialMode = parsedMode;
            }
        }
        return new ElevationSetupPlan(
            InstallUsbip: args.Contains("--setup-usbip"),
            EnableBtDs5: args.Contains("--setup-bt-ds5"),
            EnableOverclock: args.Contains("--setup-oc"),
            SetHidHide: hid,
            SetAlwaysAdmin: args.Contains("--setup-always-admin"),
            MarkOobeDone: args.Contains("--oobe-done"),
            ShowBtReadyHud: args.Contains("--hud-bt-ready"),
            ProfileIndex: profIdx,
            InitialMode: initialMode,
            InitialModeBluetooth: initialMode.HasValue && args.Contains("--setup-mode-bt"));
    }
}

public partial class App
{
    static string PermissionFile=>Path.Combine(Settings.Folder,"startup-permission.txt");
    internal bool? AlwaysAdmin {get;private set;}
    bool permissionPending;
    internal static bool? ParsePermission(string? value)=>value switch{
        "ask-admin"=>true,"standard"=>false,_=>null
    };
    internal static bool AutoRequest(bool? preference,bool elevated,bool setup,bool packaged=false)=>
        preference==true && !elevated && !setup && !packaged;

    internal void SetPermission(bool value){
        if(!Testing){
            // Verify/update Task Scheduler state BEFORE persisting preference so AlwaysAdmin and login startup never diverge.
            SyncLoginStorageForPermission(value);
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(PermissionFile+".tmp",value?"ask-admin":"standard");
            File.Move(PermissionFile+".tmp",PermissionFile,true);
        }
        AlwaysAdmin=value;
        permissionPending=false;
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct ShellExecuteInfo{
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);

    [DllImport("kernel32.dll",SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint WaitForSingleObject(nint hHandle,uint dwMilliseconds);

    const uint SeeMaskNoCloseProcess=0x00000040u;
    const uint SeeMaskFlagNoUi=0x00000400u;
    const int SwShowNormal=1;

    static nint LaunchElevatedWithOwner(nint owner,string file,string args,string workDir){
        var sei=new ShellExecuteInfo{
            cbSize=Marshal.SizeOf<ShellExecuteInfo>(),
            fMask=SeeMaskNoCloseProcess|SeeMaskFlagNoUi,
            hwnd=owner,
            lpVerb="runas",
            lpFile=file,
            lpParameters=args,
            lpDirectory=workDir,
            nShow=SwShowNormal
        };
        if(!ShellExecuteExW(ref sei))throw new Win32Exception(Marshal.GetLastWin32Error());
        if(sei.hProcess==0)throw new IOException(L.T("无法启动管理员实例。","Failed to launch elevated instance."));
        return sei.hProcess;
    }

    // A one-use rendezvous keeps the previous instance alive until the user
    // accepts UAC and the new instance reaches OnLaunched in the same account.
    static string ReadyName(Guid ticket)=>@"Local\DualFusion.Relaunch."+ticket.ToString("N");
    static void AwaitPrevious(string[] args){
        if(!VirtualSense.Elevated || args.Length<4 || !Guid.TryParseExact(args[2],"N",out var ticket)
            || !int.TryParse(args[3],out int pid))throw new InvalidOperationException(L.T("重启参数无效。","Invalid restart parameters."));
        using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
        if(args.Length<5 || user.User?.Value!=args[4])throw new InvalidOperationException(L.T("请使用同一 Windows 账户。","Please use the same Windows account."));
        using var previous=Process.GetProcessById(pid);
        using var current=Process.GetCurrentProcess();
        if(previous.SessionId!=current.SessionId ||
           !string.Equals(previous.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("无法确认原程序。","Could not verify previous instance."));
        using var ready=EventWaitHandle.OpenExisting(ReadyName(ticket));
        ready.Set();
        if(!previous.WaitForExit(15000))throw new TimeoutException(L.T("原程序尚未退出，已取消重启。","Previous instance did not exit in time; restart canceled."));
    }
    internal static string ResumeFlags(bool tray,bool settings,bool paused)=>
        (tray?" --tray":settings?" --permissions":"")+(paused?" --paused":"");

    internal async Task<bool> RequestAdminAsync(bool tray=false,bool settings=false,ElevationSetupPlan? setupPlan=null){
        if(Testing || VirtualSense.Elevated || quitting || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)return false;
        Window? ownerWin=settings && companionWindow is {AppWindow.IsVisible:true} ? companionWindow
            : !settings && onboarding is {IsVisible:true} ? onboarding.HostWindow
            : Coordinator?.IsPrimaryVisible==true ? quickWindow
            : null;
        nint owner=ownerWin==null?0:Handle(ownerWin);
        try{
            if(Draft.IsDirty && !SaveDraft())throw new IOException(saveError!=""?saveError:L.T("请先保存方案，再申请权限。","Save profiles before requesting elevation."));
            if(dirty)Save();
            if(dirty)throw new IOException(L.T("请先保存方案，再申请权限。","Save profiles before requesting elevation."));
            var ticket=Guid.NewGuid();
            using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,ReadyName(ticket));
            using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
            string userSid=user.User?.Value??"";
            string extra=setupPlan is {HasAny:true} sp?ElevationSetupPlan.ToFlags(sp):"";
            string args=$"--restart-admin {ticket:N} {Environment.ProcessId} {userSid}"+ResumeFlags(tray,settings,Paused)+extra;
            // Run ShellExecuteExW("runas") with explicit owner HWND + SEE_MASK_FLAG_NO_UI off the UI thread so UAC
            // parents directly over Onboarding/QuickFlyout without duplicate system error popups or UI freeze.
            bool started=await Task.Run(()=>{
                nint childHandle=LaunchElevatedWithOwner(tray?0:owner,Environment.ProcessPath!,args,AppContext.BaseDirectory);
                try{
                    long deadline=Environment.TickCount64+30_000;
                    while(Environment.TickCount64<deadline){
                        if(ready.WaitOne(100))return WaitForSingleObject(childHandle,0)!=0;
                        if(WaitForSingleObject(childHandle,0)==0)return false;
                    }
                    return ready.WaitOne(0) && WaitForSingleObject(childHandle,0)!=0;
                }finally{
                    CloseHandle(childHandle);
                }
            });
            if(!started)throw new IOException(L.T("管理员实例未能启动，当前实例继续运行。","Elevated instance did not start; continuing normally."));
            Quit();
            return true;
        }catch(Win32Exception ex) when(ex.NativeErrorCode==1223){
            // Windows UAC was declined. Do not retry during this session.
        }catch(Exception ex){
            Log.Write("申请权限："+ex.Message);
            if(!tray){
                XamlRoot? hostRoot=null;
                ElementTheme hostTheme=ElementTheme.Default;
                if(!settings && onboarding is {IsVisible:true} ob && ob.CaptureRoot.XamlRoot!=null){
                    hostRoot=ob.CaptureRoot.XamlRoot;
                    hostTheme=ob.CaptureRoot.RequestedTheme;
                }else if(settings && companionWindow is {AppWindow.IsVisible:true} && companion?.XamlRoot!=null){
                    hostRoot=companion.XamlRoot;
                    hostTheme=companion.RequestedTheme;
                }else if(Coordinator?.IsPrimaryVisible==true && quickView?.XamlRoot!=null){
                    hostRoot=quickView.XamlRoot;
                    hostTheme=quickView.RequestedTheme;
                }
                if(hostRoot!=null)await ShowMessageAsync(hostRoot,hostTheme,"DualFusion",ex.Message);
                else Shell.MessageBox(owner,ex.Message,"DualFusion",48);
            }
        }
        return false;
    }

    void OfferPermission(FrameworkElement panel,Window host){
        if(Testing || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild || !permissionPending || Busy)return;
        if(!panel.IsLoaded){
            void Ready(object sender,RoutedEventArgs e){
                panel.Loaded-=Ready;
                if(host.AppWindow.IsVisible)OfferPermission(panel,host);
            }
            panel.Loaded+=Ready;
            return;
        }
        permissionPending=false;
        bool isCompanion=host==companionWindow;
        Busy=true;
        if(isCompanion)quickView.IsEnabled=false;else if(companion!=null)companion.IsEnabled=false;
        panel.DispatcherQueue.TryEnqueue(async ()=>{
            try{
                if(AlwaysAdmin==true && !VirtualSense.Elevated)await RequestAdminAsync(settings:isCompanion);
            }catch(Exception e){
                Log.Write("启动权限："+e.Message);
                if(panel.XamlRoot!=null)await ShowMessageAsync(panel.XamlRoot,panel.RequestedTheme,L.T("启动权限","Startup Privileges"),e.Message);
            }finally{
                Busy=false;
                if(!quitting){quickView.IsEnabled=true;if(companion!=null)companion.IsEnabled=true;}
            }
        });
    }
}

public sealed partial class Dashboard
{
    Grid BuildPermissionInlineRow(){
        bool elevated=VirtualSense.Elevated;
        AdminToggle=CreateBoundToggle(L.T("每次启动以管理员运行","Always run as administrator"),app.AlwaysAdmin==true,app.SetPermission);
        FrameworkElement trailing=AdminToggle;
        if(!elevated){
            var elevateBtn=new Button{
                Content=L.T("提权重启","Elevate"),
                Height=26,
                Padding=new(8,0,8,0),
                CornerRadius=new(4),
                FontSize=11.5
            };
            elevateBtn.Click+=async (_,_)=>{
                if(app.Busy)return;
                app.Busy=true;
                try{await app.RequestAdminAsync(settings:true);}
                finally{app.Busy=false;}
            };
            trailing=new StackPanel{
                Orientation=Orientation.Horizontal,
                Spacing=8,
                VerticalAlignment=VerticalAlignment.Center,
                Children={elevateBtn,AdminToggle}
            };
        }
        bool taskActive=elevated && app.StartAtLogin && !StoreEnv.IsStoreBuild && !StoreEnv.IsPackaged && ElevatedStartupTask.CachedExists;
        string sub=elevated
            ?(taskActive?L.T("当前：管理员权限（开机免 UAC）","Active: Administrator (UAC-free login)"):L.T("当前：管理员权限","Active: Administrator"))
            :L.T("当前：标准权限（1000Hz 与虚拟 DS5 需提权）","Standard (1000Hz & DS5 require admin)");
        return MakeInlineRow("\uEA18",L.T("管理员模式","Run as admin"),sub,trailing,compact:true);
    }
}
